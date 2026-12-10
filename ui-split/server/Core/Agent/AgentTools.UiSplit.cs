using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// 拆 UI 流水线工具（ui_split_*）：与其它工具一样常驻、直接按名调用。
/// 服务实例由宿主装配（UiSplitRuntime 单点）；未装配时如实报「未装配」。
/// 工具只做参数解析与调用，业务规则在 UiSplitService（唯一实现，§18）。
/// ui-split 身份：screen 一元（老仓库 projectId/canvasId/nodeId 三元收敛）；actor 恒 agent:builtin。
/// </summary>
public sealed partial class AgentTools
{
    const string UiSplitActor = "agent:builtin";

    /// <summary>提交类工具（generate/extract/edit）结果的统一口径：提交 ≠ 成功，结果以任务终态为准。</summary>
    public const string SubmittedNote = "只代表已提交排队，不代表生成成功；结果要等任务结束才知道。";

    /// <summary>作业定位：screenId（入参缺省用会话游标）+ jobId。screen 都没有 = 明确报错。</summary>
    (string ScreenId, UiSplitSnapshot Job) UiSplitScope(JsonElement args)
    {
        if (_uiSplit == null)
            throw new InvalidOperationException("拆 UI 服务未装配（后端未构造 UiSplitService）" + DeployIssue);
        var screenId = ResolveScreenId(args);
        // 缺 jobId 是「跳过了开工」，不是参数写错：明确指路 ui_split_start（它的返回里带 jobId）。
        if (string.IsNullOrWhiteSpace(Str(args, "jobId")))
            throw new InvalidOperationException(
                "缺少参数: jobId。本工具作用于拆 UI 作业，作业要先开工才有：先调 ui_split_start（返回里带 jobId），" +
                "再把这个 jobId 带进本次调用；已经开过工但手头没有 jobId 时，ui_split_status 不带 jobId 会列出该界面的全部作业");
        var job = _uiSplit.Resolve(screenId, Str(args, "jobId"));
        return (screenId, job);
    }

    /// <summary>screenId：入参显式优先，缺省用会话游标；都没有 = 明确报错（不猜）。</summary>
    string ResolveScreenId(JsonElement args)
    {
        var fromArgs = Str(args, "screenId");
        if (!string.IsNullOrWhiteSpace(fromArgs)) return fromArgs!;
        if (!string.IsNullOrWhiteSpace(ScreenId)) return ScreenId!;
        throw new InvalidOperationException("未指定 screenId，且会话没有绑定界面");
    }

    /// <summary>占位界面 id：还没有界面的对话挂在它上面（前端新对话的缺省）。唯一出处，宿主与 Db 同用。</summary>
    public const string NoScreenId = "default";

    /// <summary>对话已属于真实界面时的拒绝语（建界面前拦下，不建、不改挂）。</summary>
    public static string ScreenBoundRefusal(string screenId) =>
        $"这段对话属于界面「{screenId}」，对话按界面隔离，不能新建或换到别的界面。" +
        "请告诉用户：点顶栏「+界面」新建一个界面，在新界面里重新开始对话。";

    /// <summary>ui_split_new_screen：新建界面，本会话和之后的工具缺省都落到它上面（宿主负责建行、改挂会话、通知前端切过去）。
    /// 只允许占位对话（NoScreenId）调用；已在真实界面上的对话直接拒绝，不建界面。</summary>
    string UiSplitNewScreen(JsonElement args)
    {
        if (CreateScreen == null)
            throw new InvalidOperationException("新建界面未装配（宿主没有注入建界面入口）" + DeployIssue);
        if (!string.IsNullOrEmpty(ScreenId) && ScreenId != NoScreenId)
            throw new InvalidOperationException(ScreenBoundRefusal(ScreenId));
        var title = RequireStr(args, "title").Trim();
        var screenId = CreateScreen(title);
        ScreenId = screenId;
        return Ok(new { ok = true, screenId, title });
    }

    /// <summary>ui_split_canvas_size：改画布尺寸（宽高必须是 16 的倍数，非法即拒并给出上下两个最近合法值）。
    /// 判定与像素搬运在 CanvasResize / UiSplitService.ResizeCanvas（唯一实现）。</summary>
    string UiSplitCanvasSize(JsonElement args)
    {
        if (_uiSplit == null)
            throw new InvalidOperationException("拆 UI 服务未装配（后端未构造 UiSplitService）" + DeployIssue);
        var screenId = ResolveScreenId(args);
        // 宽高必须是整数：schema 只声明 number，小数在这里明确拒绝（不静默 round）。
        var width = RequireInt(args, "width");
        var height = RequireInt(args, "height");
        var result = _uiSplit.ResizeCanvas(screenId, width, height, Str(args, "anchor"), UiSplitActor);
        return Ok(new
        {
            ok = true,
            screenId,
            width = result.Width,
            height = result.Height,
            scope = result.Scope,
            versionKey = result.VersionKey,
            offset = new { dx = result.Dx, dy = result.Dy },
            note = result.Scope == "draft"
                ? $"画布已改为 {result.Width}×{result.Height}（记进当前版本草稿的一步，编辑器里可见、可撤销；收工时随版本落盘）。" +
                  $"旧内容按锚点平移了 ({result.Dx},{result.Dy})，没有重采样。" +
                  "已写好的元素 bbox 不会跟着缩放——改完画布要核对 bbox 是否还落在画布内。"
                : $"该界面还没有图：画布尺寸记进生图意图（{result.Width}×{result.Height}）。" +
                  "版面用 ui_split_layout 写（bbox 须在这个尺寸内），出图用 ui_split_generate（按画布上现有版面）。",
        });
    }

    /// <summary>
    /// ui_split_generate：按元素清单生成一屏 UI 图（元素清单 → MOSS layout JSON → 提交生图模型）。
    /// **提交即返回 taskId，不轮询**：终态由任务终态联动落成版本（UiSplitService.LandGeneratedVersion）。
    /// </summary>
    string UiSplitGenerate(JsonElement args)
    {
        if (_uiSplit == null)
            throw new InvalidOperationException("拆 UI 服务未装配（后端未构造 UiSplitService）" + DeployIssue);
        var screenId = ResolveScreenId(args);

        // 模型一律按角色解析（agent 不选模型）。
        var result = _uiSplit.Generate(screenId,
            null, null,
            (int?)Num(args, "seed"), (int?)Num(args, "count"), UiSplitActor);

        return Ok(new
        {
            ok = true,
            screenId,
            taskId = result.TaskId,
            submitted = true,
            model = new { providerId = result.ProviderId, modelId = result.ModelId },
            canvas = new { w = result.CanvasW, h = result.CanvasH },
            itemCount = result.ItemCount,
            note = SubmittedNote +
                   "已提交生图（异步，长任务：几分钟到十几分钟）。**向用户报 taskId 后停手，不要轮询**；" +
                   "用户问进度或回来验收时再查一次。" +
                   "图落地后是该界面的新版本：等用户回来说继续/验收，再 ui_split_start 开工走既有拆层流程。",
        });
    }

    /// <summary>
    /// ui_split_layout：支持二选一（互斥）：
    /// 1) 全量写版面（layout = 结构化 <see cref="MossLayoutDoc"/>），调用 <see cref="UiSplitService.WriteLayout"/>，返回每条分配好的 id + rect 与编译字数/提醒；
    /// 2) 增量修版面（ops = <see cref="LayoutPatchOps"/>，含语义化 move），调用 <see cref="UiSplitService.PatchLayout"/>，返回变更前后 before → after 摘要与编译字数/提醒。
    /// 只写版面、不提交任何生图（ui_split_generate 只读它）。
    /// </summary>
    string UiSplitLayout(JsonElement args)
    {
        if (_uiSplit == null)
            throw new InvalidOperationException("拆 UI 服务未装配（后端未构造 UiSplitService）" + DeployIssue);
        var screenId = ResolveScreenId(args);
        var hasLayout = args.TryGetProperty("layout", out var layoutEl) && layoutEl.ValueKind != JsonValueKind.Null;
        var hasOps = args.TryGetProperty("ops", out var opsEl) && opsEl.ValueKind != JsonValueKind.Null;
        if (hasLayout && hasOps)
            throw new InvalidOperationException("layout 与 ops 不能同时传：全量写版面用 layout，增量修改/语义移动用 ops，二选一");
        if (!hasLayout && !hasOps)
            throw new InvalidOperationException("缺少 layout 或 ops（二选一）：全量写版面传 layout，增量修改/语义移动传 ops");

        if (hasLayout)
        {
            var result = _uiSplit.WriteLayout(screenId, LayoutArg(layoutEl), UiSplitActor);
            var baseNote = "版面已写到画布上（框可见），**没有提交任何生图**。把框位置给用户看，等用户确认或要求修改；" +
                           "后续微调可用 ui_split_layout 的 ops（如 ops.move 按 id 语义移动），用户要出图时再调 ui_split_generate（它只按画布上现有的版面生成）。";
            var note = result.Warning == null
                ? $"{baseNote}（MOSS 编译后提示词 {result.CompiledChars}/{result.PromptCharLimit} 字符）"
                : $"{baseNote}\n【超长提醒】{result.Warning}";
            return Ok(new
            {
                ok = true,
                screenId,
                submitted = false,
                canvas = new { w = result.CanvasW, h = result.CanvasH },
                itemCount = result.ItemCount,
                items = result.Items.Select(it => new
                {
                    id = it.Id,
                    label = it.Label,
                    rect = new { x = it.Rect.X, y = it.Rect.Y, w = it.Rect.W, h = it.Rect.H },
                }),
                compiledPromptChars = result.CompiledChars,
                promptCharLimit = result.PromptCharLimit,
                warning = result.Warning,
                note,
            });
        }

        var patchResult = _uiSplit.PatchLayout(screenId, PatchOpsArg(opsEl), UiSplitActor);
        var patchNoteBase = $"版面已按增量补丁更新（框可见，**没有提交任何生图**）：{patchResult.Patch.SummaryText}。" +
                            "用户要出图时再调 ui_split_generate（它只按画布上现有的版面生成）。";
        var patchNote = patchResult.Warning == null
            ? $"{patchNoteBase}（MOSS 编译后提示词 {patchResult.CompiledChars}/{patchResult.PromptCharLimit} 字符）"
            : $"{patchNoteBase}\n【超长提醒】{patchResult.Warning}";
        return Ok(new
        {
            ok = true,
            screenId,
            submitted = false,
            canvas = new { w = patchResult.CanvasW, h = patchResult.CanvasH },
            itemCount = patchResult.ItemCount,
            summary = patchResult.Patch.SummaryText,
            changes = patchResult.Patch.Changes.Select(c => new
            {
                id = c.Id,
                action = c.Action,
                before = c.BeforeRect == null ? null : new { x = c.BeforeRect.X, y = c.BeforeRect.Y, w = c.BeforeRect.W, h = c.BeforeRect.H },
                after = c.AfterRect == null ? null : new { x = c.AfterRect.X, y = c.AfterRect.Y, w = c.AfterRect.W, h = c.AfterRect.H },
                detail = c.Detail,
            }),
            docChanges = patchResult.Patch.DocChanges,
            items = patchResult.Patch.Doc.Items.Select(it => new
            {
                id = it.Id,
                label = it.Label,
                rect = new { x = it.Rect.X, y = it.Rect.Y, w = it.Rect.W, h = it.Rect.H },
            }),
            compiledPromptChars = patchResult.CompiledChars,
            promptCharLimit = patchResult.PromptCharLimit,
            warning = patchResult.Warning,
            note = patchNote,
        });
    }

    /// <summary>
    /// ui_split_layout 的 layout 参数：结构化 <see cref="MossLayoutDoc"/> 对象（或其 JSON 文本）。
    /// 解析经 <see cref="ScreenLayout.Read"/>（校验并补齐缺省 id）；落库前的硬校验在 WriteLayout。
    /// </summary>
    static MossLayoutDoc LayoutArg(JsonElement el)
    {
        var text = el.ValueKind == JsonValueKind.String ? el.GetString()! : el.GetRawText();
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("layout 不能为空");
        return ScreenLayout.Read(text);
    }

    static readonly string[] LayoutPatchOpsKeys =
    {
        "add", "update", "move", "remove", "reorder",
        "canvas", "summary", "style", "vertical", "characters",
    };

    /// <summary>
    /// ui_split_layout 的 ops 参数解析为强类型 <see cref="LayoutPatchOps"/>：
    /// 严格校验顶层字段名（未知字段明确拒绝），move 每项接受平铺的 { id, up?, down?, left?, right?, dx?, dy?, w?, h?, dw?, dh?, anchor?, align?, relativeTo?, margin?, clamp? }，
    /// 经 <see cref="UiSplitService.ReadBoxTransformOrThrow"/> 单源解析。
    /// </summary>
    static LayoutPatchOps PatchOpsArg(JsonElement opsEl)
    {
        if (opsEl.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("ops 必须是 JSON 对象");

        var extra = opsEl.EnumerateObject()
            .Select(p => p.Name)
            .Where(n => !LayoutPatchOpsKeys.Contains(n, StringComparer.Ordinal))
            .ToList();
        if (extra.Count > 0)
            throw new InvalidOperationException(
                $"ops 有不认识的字段 {string.Join("、", extra.Select(n => $"\"{n}\""))}。ops 字段只认：{string.Join("、", LayoutPatchOpsKeys)}");

        IReadOnlyList<MossLayoutItem>? add = null;
        IReadOnlyList<LayoutItemUpdate>? update = null;
        IReadOnlyList<LayoutItemMove>? move = null;
        IReadOnlyList<string>? remove = null;
        IReadOnlyList<string>? reorder = null;
        LayoutCanvasPatch? canvas = null;
        LayoutSummaryPatch? summary = null;
        string? style = null;
        bool? vertical = null;
        IReadOnlyList<string>? characters = null;
        var hasAny = false;

        if (opsEl.TryGetProperty("add", out var addEl) && addEl.ValueKind != JsonValueKind.Null)
        {
            if (addEl.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("ops.add 必须是数组");
            var list = new List<MossLayoutItem>();
            var i = 0;
            foreach (var itemEl in addEl.EnumerateArray())
            {
                if (itemEl.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"ops.add[{i}] 必须是对象");
                list.Add(DeserializePatchPart<MossLayoutItem>(itemEl, $"ops.add[{i}]"));
                i++;
            }
            add = list;
            hasAny = true;
        }

        if (opsEl.TryGetProperty("update", out var updEl) && updEl.ValueKind != JsonValueKind.Null)
        {
            if (updEl.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("ops.update 必须是数组");
            var list = new List<LayoutItemUpdate>();
            var i = 0;
            foreach (var itemEl in updEl.EnumerateArray())
            {
                if (itemEl.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"ops.update[{i}] 必须是对象");
                if (string.IsNullOrWhiteSpace(Str(itemEl, "id")))
                    throw new InvalidOperationException($"ops.update[{i}] 缺少非空 id");
                list.Add(DeserializePatchPart<LayoutItemUpdate>(itemEl, $"ops.update[{i}]"));
                i++;
            }
            update = list;
            hasAny = true;
        }

        if (opsEl.TryGetProperty("move", out var moveEl) && moveEl.ValueKind != JsonValueKind.Null)
        {
            if (moveEl.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("ops.move 必须是数组");
            var list = new List<LayoutItemMove>();
            var i = 0;
            foreach (var mvEl in moveEl.EnumerateArray())
            {
                if (mvEl.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"ops.move[{i}] 必须是对象（{{id, up?, down?, ...}}）");
                var id = Str(mvEl, "id");
                if (string.IsNullOrWhiteSpace(id))
                    throw new InvalidOperationException($"ops.move[{i}] 缺少非空 id");
                var transform = UiSplitService.ReadBoxTransformOrThrow(mvEl, $"ops.move[{i}]（id={id}）", allowIdField: true);
                list.Add(new LayoutItemMove(id!.Trim(), transform));
                i++;
            }
            move = list;
            hasAny = true;
        }

        if (opsEl.TryGetProperty("remove", out var rmEl) && rmEl.ValueKind != JsonValueKind.Null)
        {
            remove = DeserializePatchPart<List<string>>(rmEl, "ops.remove");
            hasAny = true;
        }

        if (opsEl.TryGetProperty("reorder", out var roEl) && roEl.ValueKind != JsonValueKind.Null)
        {
            reorder = DeserializePatchPart<List<string>>(roEl, "ops.reorder");
            hasAny = true;
        }

        if (opsEl.TryGetProperty("canvas", out var canvasEl) && canvasEl.ValueKind != JsonValueKind.Null)
        {
            if (canvasEl.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("ops.canvas 必须是 {width, height} 对象");
            canvas = DeserializePatchPart<LayoutCanvasPatch>(canvasEl, "ops.canvas");
            hasAny = true;
        }

        if (opsEl.TryGetProperty("summary", out var sumEl) && sumEl.ValueKind != JsonValueKind.Null)
        {
            if (sumEl.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("ops.summary 必须是对象");
            summary = DeserializePatchPart<LayoutSummaryPatch>(sumEl, "ops.summary");
            hasAny = true;
        }

        if (opsEl.TryGetProperty("style", out var styleEl) && styleEl.ValueKind != JsonValueKind.Null)
        {
            if (styleEl.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("ops.style 必须是字符串");
            style = styleEl.GetString();
            hasAny = true;
        }

        if (opsEl.TryGetProperty("vertical", out var vertEl) && vertEl.ValueKind != JsonValueKind.Null)
        {
            if (vertEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("ops.vertical 必须是布尔值");
            vertical = vertEl.GetBoolean();
            hasAny = true;
        }

        if (opsEl.TryGetProperty("characters", out var charsEl) && charsEl.ValueKind != JsonValueKind.Null)
        {
            characters = DeserializePatchPart<List<string>>(charsEl, "ops.characters");
            hasAny = true;
        }

        if (!hasAny)
            throw new InvalidOperationException(
                $"ops 不能为空：至少提供一项操作（{string.Join(" / ", LayoutPatchOpsKeys)}）");

        return new LayoutPatchOps(add, update, move, remove, reorder, canvas, summary, style, vertical, characters);
    }

    static T DeserializePatchPart<T>(JsonElement el, string where)
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(el.GetRawText(), MossLayoutDoc.JsonOpts);
            if (value == null)
                throw new InvalidOperationException($"{where} 反序列化为空");
            return value;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{where} 结构非法：{ex.Message}", ex);
        }
    }

    /// <summary>取整数字段：缺 / 非数字 / 非整数都明确报错（不静默 round）。</summary>
    static int RequireInt(JsonElement args, string name)
    {
        var v = Num(args, name)
            ?? throw new InvalidOperationException($"缺少参数: {name}（必须是整数像素）");
        if (Math.Abs(v - Math.Round(v)) > double.Epsilon)
            throw new InvalidOperationException($"{name} 必须是整数像素，收到 {v}");
        return (int)Math.Round(v);
    }

    /// <summary>ui_split_start：给一个界面的当前版本开作业（已有进行中 = 原样返回；已停止 = 恢复）。
    /// costConfirmation 按 skill 收进作业记录（ui-split 无按次扣费硬闸，缺省落空串）；restart/restartConfirmation 照旧硬校验。</summary>
    string UiSplitStart(JsonElement args)
    {
        if (_uiSplit == null)
            throw new InvalidOperationException("拆 UI 服务未装配（后端未构造 UiSplitService）" + DeployIssue);
        var screenId = ResolveScreenId(args);
        var restart = args.TryGetProperty("restart", out var rs) && rs.ValueKind == JsonValueKind.True;
        var result = _uiSplit.Start(
            screenId,
            Str(args, "start") ?? "existing",
            costConfirmation: Str(args, "costConfirmation")?.Trim() ?? "",
            UiSplitActor,
            restart,
            Str(args, "restartConfirmation"));
        var note = restart
            ? "已从头来：该版本草稿已丢弃，旧作业标为已丢弃（不保存、不出版本），新作业已开。下一步：ui_split_view mode=source 看图 → ui_split_plan 写清单。"
            : result.Created
            ? "作业已建。下一步：ui_split_view mode=source 看图标元素 → ui_split_plan 写清单。"
            : result.Resumed
                ? "这是之前停止的作业，已恢复进行中；先 ui_split_status 看进度接着做。"
                : "该界面已有进行中的作业，直接接着做（没有新建）。";
        return Ok(new
        {
            ok = true,
            jobId = result.Job.JobId,
            screenId = result.Job.ScreenId,
            created = result.Created,
            resumed = result.Resumed,
            source = new { result.Job.SourceVariantId, result.Job.SourceW, result.Job.SourceH },
            restartConfirmation = result.Job.RestartConfirmation,
            note,
        });
    }

    /// <summary>ui_split_status：查作业（进度计数 + 每个元素的真实任务状态 + 被谁挡着）。jobId 不给 = 列界面的作业。</summary>
    string UiSplitStatus(JsonElement args)
    {
        if (_uiSplit == null)
            throw new InvalidOperationException("拆 UI 服务未装配（后端未构造 UiSplitService）" + DeployIssue);
        var screenId = ResolveScreenId(args);
        var jobId = Str(args, "jobId");
        if (string.IsNullOrWhiteSpace(jobId))
        {
            var jobs = _uiSplit.ListJobs(screenId);
            return Ok(new
            {
                ok = true,
                jobs = jobs.Select(j => new
                {
                    jobId = j.JobId,
                    status = j.Status,
                    stage = _uiSplit.StageOf(j.ToJob()),
                    revision = j.Revision,
                    updatedAt = j.UpdatedAt,
                }),
                note = jobs.Count == 0 ? "这个界面还没有拆 UI 作业；ui_split_start 开工" : "列出全部作业，带 jobId 再查详情",
            });
        }
        var snap = _uiSplit.Resolve(screenId, jobId);
        var payload = _uiSplit.StatusPayload(snap);
        return Ok(payload);
    }

    /// <summary>
    /// ui_split_plan：写入或调整**拆层元素清单**（增/改/删名称、分类、bbox、层级）。
    /// 只管作业里的 split bbox（拆层事实，job.elements）；**必须带 jobId**——生图清单（MOSS bbox）在 screens.layout_json，
    /// 由画布上的 MOSS json node 编辑，不经过本工具（两者的边界见 skill）。
    /// </summary>
    string UiSplitPlan(JsonElement args)
    {
        var (_, snap) = UiSplitScope(args);
        var hasOps = args.TryGetProperty("add", out _) || args.TryGetProperty("update", out _) || args.TryGetProperty("remove", out _)
                     || args.TryGetProperty("stageDone", out _);
        if (!hasOps)
            throw new InvalidOperationException("add / update / remove / stageDone 至少给一个");
        var result = _uiSplit!.Plan(snap, args, UiSplitActor);
        // 改框作废：框/形状改过的元素，之前按旧框切出的抠图结果（含已采用的）全部失效，必须重抠——明说，别让 agent 沿用旧结果。
        var stale = UiSplitService.StaleSummary(result.Job);
        return Ok(new
        {
            ok = true,
            jobId = result.Job.JobId,
            elements = result.Job.Elements.Select(e => new { e.Id, e.Name, e.Category, e.Bbox, e.Shape, e.Z, e.State }),
            stagesDeclared = result.Job.StagesDeclared,
            staleResults = stale,
            note = "清单已更新。查漏/对齐框/层级每做完一步，带 stageDone 声明一次（omission_check|align|layering）。" +
                   "下一步通常：ui_split_view mode=boxes 核对（找漏）→ mode=crops 预裁剪检查。" +
                   (stale.Count > 0
                       ? "\n【旧结果已失效，必须重抠】改框/改形状的元素，之前按旧框切出的抠图结果作废：不能采用、已采用的也不能带着收工，" +
                         "用 ui_split_extract 重新提交（已采用的元素可重抠）：\n" + string.Join("\n", stale)
                       : ""),
        });
    }

    /// <summary>ui_split_view：把图摆好给模型看（source/boxes/crops/compare/recompose/text/background）。</summary>
    async Task<string> UiSplitViewAsync(JsonElement args, CancellationToken ct)
    {
        var (_, snap) = UiSplitScope(args);
        var mode = RequireStr(args, "mode");
        var batch = _uiSplit!.View(snap, mode, args, UiSplitActor);
        foreach (var image in batch.Images)
        {
            QueueImageForModel(image.Png);
        }
        var note = ViewNote(mode, batch.RemainingPages, batch.Warning);
        return Ok(new
        {
            ok = true,
            mode,
            jobId = snap.Job.JobId,
            // 每张图各自说明：包含哪些元素、各自取自原图哪个矩形、缩放比例（换算回原图坐标用）
            sheets = batch.Images.Select((img, i) => new
            {
                sheet = i + 1,
                width = img.Width,
                height = img.Height,
                elements = img.Panels.Select(p => new { p.Index, p.Label, p.SourceRect, p.Scale }),
            }),
            remainingPages = batch.RemainingPages,
            note,
        });
    }

    /// <summary>boxes/crops 结果必带的漏框提醒（框检查流程要在工具上提醒检查有没有漏掉的元素）。</summary>
    public const string OmissionCheckHint =
        "检查有没有漏掉的元素：裁片只放大框里的东西，框外的看不到。用 boxes 带 region 把整屏逐块放大，" +
        "找不属于背景、却不在任何框里的东西（底板/衬底、分隔线、装饰线、角标、小图标等）；版面里没有、图上画出来的也要补进清单。";

    /// <summary>哪些 mode 的结果要带漏框提醒（boxes/crops）；其它返回 null。</summary>
    public static string? ViewHintFor(string mode) => mode switch
    {
        "boxes" or "crops" => OmissionCheckHint,
        "background" => "这是当前底图（草稿此刻的底图，已采用的贴回都在里面），不是开工原图。compare 第一格是开工原图，不是现状；看现状用 background。",
        _ => null,
    };

    /// <summary>ui_split_view 结果的 note：分页/附图说明，再拼上 mode 对应的提醒，最后是 compare 的被抹告知。</summary>
    string ViewNote(string mode, int remainingPages, string? warning)
    {
        var note = remainingPages > 0
            ? $"图已附在本结果后（同轮内直接看）。还有 {remainingPages} 页，page 递增续看。"
            : ImageDeliveryNote;
        if (ViewHintFor(mode) is { } hint) note += "\n" + hint;
        return warning is null ? note : note + "\n" + warning;
    }

    /// <summary>ui_split_extract：抠元素（移除拆图任务角色）。一个元素一个任务，一批可多个；先后约束在此校验。</summary>
    string UiSplitExtract(JsonElement args)
    {
        var (_, snap) = UiSplitScope(args);
        if (!args.TryGetProperty("elements", out var elementsEl) || elementsEl.ValueKind != JsonValueKind.Array
            || elementsEl.GetArrayLength() == 0)
            throw new InvalidOperationException("elements 必填：[{id, prompt?}]，一个元素一条");
        var removeCropExpand = Num(args, "removeCropExpand");
        var cutoutCropExpand = Num(args, "cutoutCropExpand");
        var items = new List<UiSplitService.ExtractItem>();
        foreach (var e in elementsEl.EnumerateArray())
        {
            var id = e.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("elements[].id 必填");
            items.Add(new UiSplitService.ExtractItem(id,
                e.TryGetProperty("prompt", out var p) ? p.GetString() : null,
                e.TryGetProperty("removePrompt", out var rp) ? rp.GetString() : null));
        }
        var rebuildRemovals = new List<UiSplitService.RebuildRemoval>();
        if (args.TryGetProperty("rebuildRemovals", out var rrEl) && rrEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rrEl.EnumerateArray())
            {
                var rid = r.TryGetProperty("elementId", out var ridEl) ? ridEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(rid))
                    throw new InvalidOperationException("rebuildRemovals[].elementId 必填");
                rebuildRemovals.Add(new UiSplitService.RebuildRemoval(rid,
                    r.TryGetProperty("removePrompt", out var rrp) ? rrp.GetString() : null));
            }
        }
        var submissions = _uiSplit!.Extract(snap, items, UiSplitActor, removeCropExpand, cutoutCropExpand,
            rebuildRemovals.Count > 0 ? rebuildRemovals : null);
        var rebuilding = submissions.Where(s => s.RebuildId != null).ToList();
        var pacing = _uiSplit.PacingNote(_uiSplit.Resolve(snap.Job.ScreenId, snap.Job.JobId).Job);
        return Ok(new
        {
            ok = true,
            jobId = snap.Job.JobId,
            submitted = true,
            submissions = submissions.Select(s => new { s.ElementId, s.TaskId, s.BackgroundVariantId, warning = s.ErasureNote, s.RebuildId, rebuildSteps = s.RebuildSteps }),
            note = SubmittedNote + (rebuilding.Count > 0
                       ? $"智能重建已开始：先按链移除 {string.Join("、", rebuilding[0].RebuildSteps ?? Array.Empty<string>())}，再抠 {rebuilding[0].ElementId}（移除只用于重建画面，不进待审、不改底图）。进度看元素状态，链完成后会自动提交抠图。"
                       : "已提交（异步，显卡一个个出图）。") + "不要停下来等这批：" + pacing +
                   " 完成的用 ui_split_view mode=compare 看这一次再决定采用。" +
                   "有 warning 的元素：那块底图已被前面采用的元素清掉过，抠它的输入是当前底图（不会自动带回被清掉的上层），属告知；要保留它就重抠抹掉它的那个元素，并在移除提示词里写明保留它。",
        });
    }

    /// <summary>ui_split_edit：针对性处理（局部编辑任务角色）。作用于底图某区域（bbox）或某元素范围（elementId）；prompt 空 = 移除。</summary>
    string UiSplitEdit(JsonElement args)
    {
        var (_, snap) = UiSplitScope(args);
        // bbox 可选（缺省 = 按元素范围）；但给了就必须是合法对象，不能静默当成没给。
        var bbox = args.TryGetProperty("bbox", out _) ? UiSplitService.ReadBboxOrThrow(args, "ui_split_edit 参数") : null;
        var result = _uiSplit!.Edit(snap,
            Str(args, "elementId"), bbox, Str(args, "prompt"),
            (int?)Num(args, "steps"), (int?)Num(args, "seed"), UiSplitActor, Str(args, "shape"));
        return Ok(new
        {
            ok = true,
            jobId = snap.Job.JobId,
            taskId = result.TaskId,
            submitted = true,
            note = SubmittedNote + "已提交（异步）。完成后不会自动换底图：用 ui_split_status 看进度，完成后 " +
                   "ui_split_apply taskId=<该任务> 采用（只贴编辑范围那一块，不整张替换）；prompt 空 = 移除该区域。",
        });
    }

    /// <summary>ui_split_apply：采用某次结果（贴回底图 + 落智能图层 / 换底图）。</summary>
    string UiSplitApply(JsonElement args)
    {
        var (_, snap) = UiSplitScope(args);
        var result = _uiSplit!.Apply(snap,
            Str(args, "elementId"), Str(args, "taskId"), Str(args, "variantId"), UiSplitActor);
        return Ok(new
        {
            ok = true,
            jobId = snap.Job.JobId,
            elementId = Str(args, "elementId"),
            layerId = result.LayerId,
            backgroundVariantId = result.BackgroundVariantId,
            rect = result.Rect,
            note = result.LayerId != null
                ? "已落成智能图层并贴回底图（图层文档的底图层同步换新）。下一个元素继续（从顶往下）。"
                : "已采用：只把结果贴回它的范围（整图结果则整张换底），图层文档的底图层同步换新。",
        });
    }

    /// <summary>ui_split_abandon：放弃一个元素（记原因，不卡后面）。</summary>
    string UiSplitAbandon(JsonElement args)
    {
        var (_, snap) = UiSplitScope(args);
        var elementId = RequireStr(args, "elementId");
        var reason = RequireStr(args, "reason");
        var result = _uiSplit!.Abandon(snap, elementId, reason, UiSplitActor);
        return Ok(new
        {
            ok = true,
            jobId = result.Job.JobId,
            elementId,
            note = "已放弃（已记录原因）。继续下一个元素；收工时如实汇报放弃清单。",
        });
    }

    /// <summary>ui_split_discard：清掉一个元素多余的待审候选（同用户驳回；元素状态与已采用结果不动）。</summary>
    string UiSplitDiscard(JsonElement args)
    {
        var (_, snap) = UiSplitScope(args);
        var elementId = RequireStr(args, "elementId");
        var result = _uiSplit!.DiscardCandidate(snap, elementId, Str(args, "taskId"), UiSplitActor);
        return Ok(new
        {
            ok = true,
            jobId = result.Job.JobId,
            elementId,
            note = "已清掉这次候选（标为已驳回，退出待审）；元素状态与已采用的结果没动。",
        });
    }

    /// <summary>ui_split_text：建或改文字图层（后端统一渲染位图，前后端同一张结果）。</summary>
    string UiSplitText(JsonElement args)
    {
        var (_, snap) = UiSplitScope(args);
        var content = RequireStr(args, "content");
        // 旧的扁平颜色字段已并入 fill/stroke 结构：明确报错，不静默忽略（否则文字悄悄变白、模型还以为设上了）。
        foreach (var legacy in new[] { "color", "strokeColor", "strokeWidth" })
        {
            if (args.TryGetProperty(legacy, out _))
                throw new InvalidOperationException(
                    $"字段 {legacy} 已移除：颜色与描边改用 fill（纯色 {{type:\"solid\",color}} 或渐变 {{type:\"linear\",angle,stops}}）与 stroke（{{width, fill}}）");
        }
        var result = _uiSplit!.UpsertText(snap, content,
            Str(args, "font"), (double?)Num(args, "fontSize"),
            TextEffectSpec<TextRender.PaintSpec>(args, "fill"),
            TextEffectSpec<TextRender.StrokeSpec>(args, "stroke"),
            TextEffectSpec<TextRender.GlowSpec>(args, "glow"),
            TextEffectSpec<TextRender.ShadowSpec>(args, "shadow"),
            args.TryGetProperty("bold", out var b) && b.ValueKind == JsonValueKind.True,
            args.TryGetProperty("italic", out var i) && i.ValueKind == JsonValueKind.True,
            (double?)Num(args, "letterSpacing"), (double?)Num(args, "lineHeight"),
            Str(args, "hAlign"), Str(args, "vAlign"), (double?)Num(args, "opacity"),
            Str(args, "layerId"), Str(args, "elementId"),
            (int?)Num(args, "x"), (int?)Num(args, "y"), (int?)Num(args, "w"), (int?)Num(args, "h"), (int?)Num(args, "z"),
            Str(args, "name"),
            UiSplitActor);
        var fit = result.Fit;
        var overflow = new List<string>();
        if (fit.OverLeft > 0) overflow.Add($"左超 {fit.OverLeft}px");
        if (fit.OverRight > 0) overflow.Add($"右超 {fit.OverRight}px");
        if (fit.OverTop > 0) overflow.Add($"上超 {fit.OverTop}px");
        if (fit.OverBottom > 0) overflow.Add($"下超 {fit.OverBottom}px");
        return Ok(new
        {
            ok = true,
            jobId = snap.Job.JobId,
            layerId = result.LayerId,
            variantId = result.VariantId,
            width = result.Width,
            height = result.Height,
            // 超框如实报告（不自动缩放）：墨迹（笔画实际边缘）与框的尺寸，以及各方向超出的像素。
            fit = new
            {
                inkW = fit.InkW, inkH = fit.InkH, boxW = fit.BoxW, boxH = fit.BoxH,
                overLeft = fit.OverLeft, overRight = fit.OverRight, overTop = fit.OverTop, overBottom = fit.OverBottom,
            },
            note = "文字图层已落（位图由后端渲染，agent 对比与人看到的必然同一张）；带 elementId 时该元素同时标为完成。" +
                   (overflow.Count > 0
                       ? $"墨迹超出文字框（{string.Join("，", overflow)}）：字号偏大或框偏小，按 inkW/inkH 与 boxW/boxH 调字号或框后重建。"
                       : "墨迹在文字框内。") +
                   "ui_split_view mode=text layerId=<层id> 与原字并排比对，调属性重来。",
        });
    }

    /// <summary>
    /// ui_split_fonts：字体清单（系统字体 + 用户上传字体），给 ui_split_text 的 font 字段挑名字用。
    /// 与 TextRender.ListFonts 同一实现（单源 shared UiSplitPixels），不另写一份。用户字体根由宿主装配。
    /// </summary>
    string UiSplitFonts(JsonElement args)
    {
        var (systemFonts, userFonts) = TextRender.ListFonts(_fontRoot);
        return Ok(new
        {
            ok = true,
            systemFonts,
            userFonts,
            note = "ui_split_text 的 font 字段填其中一个名字（系统字体族名或用户上传字体名，不含扩展名）。" +
                   "找不到接近的字体就放弃该元素并如实说明，不要用差很多的字体糊过去。",
        });
    }

    /// <summary>文字效果对象（fill/stroke/glow/shadow）反序列化；缺省或 null = 不设。结构错误如实报出字段名。</summary>
    static T? TextEffectSpec<T>(JsonElement args, string key) where T : class
    {
        if (!args.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(v.GetRawText(), TextEffectJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{key} 结构非法: {ex.Message}");
        }
    }

    static readonly JsonSerializerOptions TextEffectJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>ui_split_finish：收工（全部元素走完才能收），返回汇总。</summary>
    string UiSplitFinish(JsonElement args)
    {
        var (_, snap) = UiSplitScope(args);
        var result = _uiSplit!.Finish(snap, UiSplitActor);
        return Ok(new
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
    }
}
