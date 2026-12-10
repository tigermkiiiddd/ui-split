using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using SkiaSharp;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Media;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.Tasks;
using UiSplitServer;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 拆 UI 作业服务（执行计划 §3/§4）：作业的读写、先后约束校验、任务提交、结果采用。
///
/// 职责边界：
/// - **作业绑定版本草稿（施工方案 §4）**：作业只在某一版的草稿上运行（键 = 作业的 SourceVersionKey）。
///   每一步（抠图采用、去字换底、文字层）都是那份草稿操作栈里的一个独立步骤；过程中不保存、不出版本；
///   收工或停止时由 <see cref="ScreenVersionSaver"/> 保存一次（新增一版）。图层文档只在草稿里；
/// - **状态权威**：作业正文落 SQLite（经 <see cref="IStudioStore"/> 的 ui_split_jobs 表，CAS 保存）；
///   生成任务的真实状态不重复存——查询时去 tasks 表现取；
/// - **几何校验**：只对 agent 自己写下的 bbox/z 做几何判断（从顶往下、元素框（自身 bbox）重叠即按从顶往下挡住），
///   不看图、不做内容质检（需求稿 §3：检查永远是大模型做）；
/// - **像素搬运**：bbox→蒙版、看图各模式、贴回、图层文档落层，全部调 shared UiSplitPixels 的纯函数与
///   <see cref="Media.LayerDocOps"/>（落层与编辑器同一个 ApplyRemoveSplit），这里不写第二份实现。
///
/// ui-split 身份：作业绑定 (screenId, SourceVersionKey)——老仓库的 projectId/canvasId/nodeId 三元收敛成 screenId 一元。
/// </summary>
public sealed partial class UiSplitService : ILayerDraftWriteObserver
{
    const string Module = "UiSplit";
    /// <summary>系统自动动作（工作底图放回等）在作业操作记录里的 actor。</summary>
    const string SystemBackupActor = "system:backup";
    const string RemoveSplitRole = "remove_split";
    const string EditorInpaintRole = "editor_inpaint";
    const int MaxCasRetries = 5;
    /// <summary>拆 UI 工作流遮罩的元素框外扩像素缺省（配置 remove_split 模型 capabilities.maskGrowPxDefault 缺失时用）。</summary>
    public const int DefaultMaskGrowPx = 20;

    /// <summary>后端装配缺失类报错的统一后缀（agent 无法通过改参数修复，只能如实告知用户）。</summary>
    const string DeployIssue = "（后端部署问题，与参数无关；停止重试，如实告诉用户）";
    /// <summary>screen 找不到时的统一去向（精确：没有建界面就只能先新建）。</summary>
    const string ScreenNotFoundHint = "（没有这个 id 的界面）。还没有界面就用 ui_split_new_screen(title) 新建";

    /// <summary>把现有 id 列进报错里（上限 20 个，超出写总数），让 agent 直接看见真实 id 而不是去猜。</summary>
    static string ExistingIds(IReadOnlyList<string> ids, string empty)
    {
        if (ids.Count == 0) return empty;
        var shown = string.Join("、", ids.Take(20));
        return ids.Count > 20 ? $"{shown} 等 {ids.Count} 个" : shown;
    }

    static string ElementsHint(UiSplitJob job)
    {
        var ids = job.Elements.Select(e => $"{e.Id}（{e.Name}）").ToList();
        return ids.Count == 0 ? "本作业还没有元素" : "本作业现有元素：" + ExistingIds(ids, "");
    }

    static string JobsHint(IEnumerable<UiSplitJobRow> rows)
    {
        var ids = rows.Select(r => $"{r.JobId}（{r.Status}）").ToList();
        return ids.Count == 0 ? "本界面还没有作业" : "本界面现有作业：" + ExistingIds(ids, "");
    }

    /// <summary>图层文档里的文字层 id 列表（图层 id 只来自 ui_split_text / ui_split_apply 的返回，这里列出可用的）。</summary>
    static string TextLayersHint(string docJson)
    {
        using var doc = JsonDocument.Parse(docJson);
        var ids = new List<string>();
        if (doc.RootElement.TryGetProperty("layers", out var layers) && layers.ValueKind == JsonValueKind.Array)
            foreach (var l in layers.EnumerateArray())
                if (l.ValueKind == JsonValueKind.Object
                    && l.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String && k.GetString() == "text"
                    && l.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    ids.Add(id.GetString()!);
        return ids.Count == 0 ? "图层文档里没有文字层" : "现有文字层 id：" + ExistingIds(ids, "");
    }

    /// <summary>开工复制底图那一步在草稿操作栈里的标签（CommitDraft 据此识别「只有这一步」）。</summary>
    public const string SplitCopyStepLabel = "进入拆 UI：复制底图";
    /// <summary>草稿里找不到工作底图层时的统一报错：只陈述事实（被撤销或被删除），不猜原因。</summary>
    const string MissingWorkingBaseMessage =
        "草稿里找不到工作底图层（被撤销或被删除了）：撤销回到它还在的那一步，或丢弃草稿从头来";
    /// <summary>agent 侧调用的 actor 前缀（HTTP 路由用 agent:builtin / agent:mcp）。强验证（采用前必须先看过）只约束它。</summary>
    const string AgentActorPrefix = "agent:";

    readonly IStudioStore _store;
    readonly AssetStore? _assets;
    readonly TaskRegistry? _tasks;
    readonly ProviderConfigBundle? _providerConfig;
    readonly EventHub? _events;
    readonly LayerDraftService _drafts;
    readonly ScreenVersionSaver _saver;
    /// <summary>草稿像素块登记/读取的唯一实现（与版本保存共用）；资产通道未装配时为 null，用到即报错。</summary>
    readonly DraftBlobAssets? _blobs;
    readonly int _viewMaxEdge;
    /// <summary>用户上传字体的查找根（&lt;root&gt;/assets/fonts/）。null = 用户字体不可用，只给系统字体。</summary>
    readonly string? _fontRoot;
    /// <summary>GH_CropRestore 遮罩口径的来源（读工作流模板；生产由宿主经 <see cref="ReadRemoveSplitCropRestore"/> 装配）。</summary>
    readonly Func<CropRestoreMask>? _cropRestoreSource;

    public UiSplitService(
        IStudioStore store,
        AssetStore? assets,
        TaskRegistry? tasks,
        ProviderConfigBundle? providerConfig,
        EventHub? events,
        LayerDraftService drafts,
        ScreenVersionSaver saver,
        int viewMaxEdge = 2048,
        Func<CropRestoreMask>? cropRestoreSource = null,
        string? fontRoot = null)
    {
        _store = store;
        _assets = assets;
        _tasks = tasks;
        _providerConfig = providerConfig;
        _events = events;
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
        _saver = saver ?? throw new ArgumentNullException(nameof(saver));
        _blobs = assets == null ? null : new DraftBlobAssets(drafts, assets);
        _viewMaxEdge = viewMaxEdge;
        _cropRestoreSource = cropRestoreSource;
        _fontRoot = fontRoot;
    }

    // ─────────────────────────── 开工 / 查询 ───────────────────────────

    public sealed record StartResult(UiSplitJob Job, bool Created, bool Resumed);

    /// <summary>
    /// 给一个 screen 的**当前版本**开作业（作业绑定该版的草稿）。同一版本已有进行中作业 → 原样返回（不新建）；
    /// 已停止的作业 → 恢复成 running 返回（人跟 agent 说"继续"的落点）。
    /// screen 没有当前版本就报错（先有产物再拆）。
    /// restart=true（从头来）必须带 restartConfirmation（用户同意丢弃草稿的原话）；缺失则拒绝，且不动草稿与作业。
    /// </summary>
    public StartResult Start(string screenId, string routeStart,
        string costConfirmation, string actor, bool restart = false, string? restartConfirmation = null)
    {
        var screen = _store.GetScreen(screenId)
            ?? throw new InvalidOperationException($"screen 不存在: '{screenId}'{ScreenNotFoundHint}");
        var versionKey = screen.CurrentVersionId
            ?? throw new InvalidOperationException($"screen {screenId} 没有当前版本（先有产物再拆）");
        var version = _store.GetVersion(screenId, versionKey)
            ?? throw new InvalidOperationException($"screen {screenId} 的版本 {versionKey} 不存在（先有产物再拆）");
        var variantId = string.IsNullOrWhiteSpace(version.VariantId)
            ? throw new InvalidOperationException($"screen {screenId} 的当前版本没有代表图（先有产物再拆）")
            : version.VariantId;

        var bytes = LoadVariantOrThrow(variantId, "原图");
        var dims = ReadDims(bytes);
        var now = DateTime.UtcNow;
        var key = new LayerDraftKey(screenId, versionKey);
        // 从头来：先校验同意原话（拒绝时不丢任何东西），再丢弃该版本当前草稿（同一入口 DiscardDraft，挂在它上面的作业一并作废），
        // 然后按下面的常规流程新开。
        if (restart)
        {
            if (string.IsNullOrWhiteSpace(restartConfirmation))
                throw new InvalidOperationException(RestartRefusalOf(screenId, key));
            DiscardDraft(screenId, key, actor, $"agent 从头来（ui_split_start restart），用户同意原话：{restartConfirmation.Trim()}");
        }
        // Open 对已有草稿原样返回；没有才由草稿服务按该版本的图层建（种子规则只在 LayerDraftService 一处）。
        // 活着的作业若丢了工作底图，先从备份放回（续做/复用都要求底图在），之后再读作业状态。
        _drafts.Open(key);
        ReconcileDraft(key);

        var existing = _store.ListUiSplitJobs(screenId, versionKey);
        var running = existing.FirstOrDefault(j => j.Status == UiSplitJob.StatusRunning);
        if (running != null)
        {
            PipeLog.Info(Module, $"start 复用进行中作业 {running.JobId} screen={screenId} version={versionKey}");
            return new StartResult(running.ToJob(), Created: false, Resumed: false);
        }
        var stopped = existing.FirstOrDefault(j => j.Status == UiSplitJob.StatusStopped);
        if (stopped != null)
        {
            // 草稿若只有开工复制底图那一步而被停止时丢掉了（见 CommitDraft），这里重新开工复制一次，作业的底图层指向新的工作底图。
            var baseNow = EnsureSplitBase(key, actor);
            var resumed = Mutate(screenId, stopped.JobId, job =>
            {
                job.Status = UiSplitJob.StatusRunning;
                job.BaseLayerId = baseNow;
                return true;
            }, actor, "resume", note: "停止的作业恢复进行");
            PipeLog.Info(Module, $"start 恢复停止作业 {stopped.JobId} screen={screenId}");
            return new StartResult(resumed.Job, Created: false, Resumed: true);
        }

        // 开工在草稿里复制底图（工作底图 + 最下面锁定的原图），作业之后所有挖空只作用在工作底图上。
        var workingBaseId = EnsureSplitBase(key, actor);
        var jobId = "uis_" + Guid.NewGuid().ToString("N")[..8];
        var job = new UiSplitJob
        {
            JobId = jobId,
            ScreenId = screenId,
            Status = UiSplitJob.StatusRunning,
            RouteStart = routeStart,
            CostConfirmation = costConfirmation,
            RestartConfirmation = restart ? restartConfirmation!.Trim() : "",
            SourceVariantId = variantId,
            SourceW = dims.W,
            SourceH = dims.H,
            SourceVersionKey = versionKey,
            BaseLayerId = workingBaseId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        if (!_store.TrySaveUiSplitJob(UiSplitJobRows.FromJob(job, 0), 0))
            throw new InvalidOperationException($"拆 UI 作业创建失败（同号已存在）: {jobId}");
        _events?.Publish("uisplit", null, screenId, taskId: jobId);
        // 工作底图备份从开工就有（刚复制好的工作底图即备份的初值）。
        ReconcileWorkingBase(job);
        PipeLog.Info(Module, $"start 新作业 {jobId} screen={screenId} version={versionKey} base={job.BaseLayerId} route={routeStart} source={variantId}({dims.W}x{dims.H}) cost={Trunc(costConfirmation, 60)}");
        return new StartResult(job, Created: true, Resumed: false);
    }

    /// <summary>
    /// 开工时的底图分层（拆 UI 原图层口径）：草稿里已有 split-original 标记 = 之前拆过，不重复复制，直接以它的工作底图继续；
    /// 没有 = 在草稿上记一步「进入拆 UI：复制底图」（可撤销），把当前底图复制成工作底图、原层锁定为原图。返回工作底图 id。
    /// </summary>
    string EnsureSplitBase(LayerDraftKey key, string actor)
    {
        var draft = _drafts.Open(key);
        if (LayerDocOps.IdOfRole(draft.Doc, LayerDocOps.RoleSplitOriginal) != null)
        {
            return LayerDocOps.IdOfRole(draft.Doc, LayerDocOps.RoleSplitWorkingBase)
                ?? throw new InvalidOperationException(MissingWorkingBaseMessage);
        }
        var stepped = RecordStepOn(key, "开工", actor, SplitCopyStepLabel,
            doc => LayerDocOps.SplitBaseSetup(doc, BaseLayerIdOf(doc)));
        return LayerDocOps.IdOfRole(stepped.Doc, LayerDocOps.RoleSplitWorkingBase)
            ?? throw new InvalidOperationException("开工复制底图后草稿里找不到工作底图层");
    }

    /// <summary>
    /// 丢弃草稿的唯一入口（编辑器「丢弃草稿」与 agent 的「从头来」都走这里，§18）：删草稿，
    /// 挂在该草稿（同 screen/versionKey）上的 running/stopped 作业一律置为 discarded——不保存、不出版本。
    /// 保存路径（收工/停止）不走这里：那是 ScreenVersionSaver 直接删草稿，作业按 done/stopped 正常结束。
    /// </summary>
    public bool DiscardDraft(string screenId, LayerDraftKey key, string actor, string reason)
    {
        var deleted = _drafts.Delete(key);
        var jobs = _store.ListUiSplitJobs(screenId, key.VersionKey)
            .Where(r => r.Status == UiSplitJob.StatusRunning || r.Status == UiSplitJob.StatusStopped)
            .Select(r => r.JobId)
            .ToList();
        foreach (var jobId in jobs)
        {
            Mutate(screenId, jobId, job =>
            {
                if (job.Status != UiSplitJob.StatusRunning && job.Status != UiSplitJob.StatusStopped) return false;
                job.Status = UiSplitJob.StatusDiscarded;
                ClearWorkingBaseBackup(job);
                return true;
            }, actor, "discard", note: $"草稿已丢弃（{reason}），作业作废，不保存、不出版本");
            PipeLog.Info(Module, $"discard {jobId} screen={screenId} version={key.VersionKey} reason={reason}");
        }
        return deleted;
    }

    /// <summary>
    /// 从头来被拒绝时的说明（只读，不动草稿与作业）：列出将丢弃的草稿步数、其中人工步数、会结束的作业。
    /// 人工步 = 草稿步骤 Actor 为 user（编辑器里人手做的改动）。
    /// </summary>
    string RestartRefusalOf(string screenId, LayerDraftKey key)
    {
        var steps = _drafts.Get(key)?.Steps ?? Array.Empty<LayerDraftStep>();
        var human = steps.Count(s => s.Actor == "user");
        var endJobs = _store.ListUiSplitJobs(screenId, key.VersionKey)
            .Where(r => r.Status == UiSplitJob.StatusRunning || r.Status == UiSplitJob.StatusStopped)
            .Select(r => r.JobId)
            .ToList();
        var jobsText = endJobs.Count == 0 ? "无进行中或已停止的作业" : $"结束作业 {string.Join("、", endJobs)}（标为已丢弃）";
        return $"从头来会丢弃该版本草稿共 {steps.Count} 步（其中人工 {human} 步，即用户在编辑器里亲手做的改动），{jobsText}，不保存、不出版本。" +
               "请先向用户说明丢掉的改动并取得同意，把用户的同意原话写进 restartConfirmation 再调用 ui_split_start（restart: true）。";
    }

    public UiSplitSnapshot? FindById(string screenId, string jobId)
    {
        var row = _store.GetUiSplitJob(screenId, jobId);
        return row == null ? null : UiSplitSnapshot.Of(row);
    }

    /// <summary>列一个 screen 的全部作业（清单视图；作业按版本草稿隔离，版本在作业正文里）。</summary>
    public List<UiSplitJobRow> ListJobs(string screenId)
        => _store.ListUiSplitJobs(screenId);

    /// <summary>
    /// 按 jobId 找作业。screenId 给了就按 screen 定位；没给就在全部界面里扫（作业号全进程唯一）。
    /// </summary>
    public UiSplitSnapshot Resolve(string? screenId, string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            throw new InvalidOperationException("jobId 必填");
        if (!string.IsNullOrWhiteSpace(screenId))
            return FindById(screenId, jobId)
                ?? throw new InvalidOperationException($"拆 UI 作业不存在: '{jobId}'。{JobsHint(_store.ListUiSplitJobs(screenId))}");
        foreach (var screen in _store.ListScreens())
        {
            var row = _store.ListUiSplitJobs(screen.ScreenId).FirstOrDefault(j => j.JobId == jobId);
            if (row != null) return UiSplitSnapshot.Of(row);
        }
        throw new InvalidOperationException($"拆 UI 作业不存在: '{jobId}'（可见的界面里没有这个作业号）");
    }

    // ─────────────────────────── 清单 ───────────────────────────

    /// <summary>
    /// 写入或调整元素清单（增、改、删）。增：不传 id 自动编 eNN；改：按 id 定位、只覆盖给了的字段；
    /// 删：按 id（已完成的也允许删——回看用的痕迹随删除一起消失，agent 想留痕就改用放弃）。
    /// </summary>
    public UiSplitSnapshot Plan(UiSplitSnapshot snap, JsonElement ops, string actor)
    {
        RequireRunning(snap.Job);
        var added = 0;
        var updated = 0;
        var removed = 0;
        var noteParts = new List<string>();

        var result = Mutate(snap.Job.ScreenId, snap.Job.JobId, job =>
        {
            var changed = false;
            // 本次新增或改名的元素：只校验它们（存量作业里历史遗留的重名不挡无关改动）。
            var touched = new List<UiSplitElement>();

            if (ops.TryGetProperty("add", out var addEl) && addEl.ValueKind == JsonValueKind.Array)
            {
                var ai = -1;
                foreach (var item in addEl.EnumerateArray())
                {
                    ai++;
                    var where = $"add[{ai}]";
                    RequireKnownFields(item, PlanAddFields, where);
                    var name = RequireName(item, where);
                    var who = $"新增元素「{name}」";
                    var e = new UiSplitElement
                    {
                        Id = NextElementId(job.Elements),
                        Name = name,
                        // 分类缺省 other（写进记录、结果里可见，不是静默吞掉）；给了不在合法表里的值 = 报错。
                        Category = CategoryArg(item) ?? ElementCategories.Other,
                        Bbox = ReadBboxOrThrow(item, who),
                        Z = (int)(Num(item, "z") ?? 0),
                        Shape = ShapeArg(item) ?? BboxMask.ShapeRect,
                        Text = Str(item, "text"),
                        Role = RoleArg(item),
                        Group = Str(item, "group") ?? "",
                    };
                    RequireTextIfImageText(e);
                    job.Elements.Add(e);
                    touched.Add(e);
                    added++;
                    changed = true;
                }
                if (added > 0) noteParts.Add($"增 {added}");
            }

            if (ops.TryGetProperty("update", out var updEl) && updEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in updEl.EnumerateArray())
                {
                    RequireKnownFields(item, PlanUpdateFields, "update");
                    var id = Str(item, "id") ?? throw new InvalidOperationException("更新元素缺 id");
                    var e = job.Elements.FirstOrDefault(x => x.Id == id)
                        ?? throw new InvalidOperationException($"要更新的元素不存在: {id}。{ElementsHint(job)}");
                    if (item.TryGetProperty("name", out _))
                    {
                        var n = RequireName(item, $"update「{id}」");
                        if (n != e.Name)
                        {
                            e.Name = n;
                            touched.Add(e);
                        }
                    }
                    if (CategoryArg(item) is { } c) e.Category = c;
                    var hasBbox = item.TryGetProperty("bbox", out var bboxEl);
                    var hasMove = item.TryGetProperty("move", out var moveEl) && moveEl.ValueKind != JsonValueKind.Null;
                    if (hasBbox && bboxEl.ValueKind != JsonValueKind.Null && hasMove)
                        throw new InvalidOperationException(
                            $"更新元素「{e.Name}」（{e.Id}）不能同时传 bbox 和 move：显式改框用 bbox，语义化移动/对齐/缩放用 move，二选一");
                    if (hasBbox && !hasMove) e.Bbox = ReadBboxOrThrow(item, $"更新元素「{e.Name}」");
                    if (hasMove)
                    {
                        var transform = ReadBoxTransformOrThrow(moveEl, $"更新元素「{e.Name}」（{e.Id}）");
                        UiSplitBbox? relativeRect = null;
                        if (!string.IsNullOrWhiteSpace(transform.RelativeTo))
                        {
                            var relId = transform.RelativeTo.Trim();
                            if (string.Equals(relId, e.Id, StringComparison.Ordinal))
                                throw new InvalidOperationException(
                                    $"更新元素「{e.Name}」（{e.Id}）的 move.relativeTo 不能指向自身");
                            var rel = job.Elements.FirstOrDefault(x => string.Equals(x.Id, relId, StringComparison.Ordinal))
                                ?? throw new InvalidOperationException(
                                    $"更新元素「{e.Name}」（{e.Id}）的 move.relativeTo 指向不存在的元素: '{relId}'。{ElementsHint(job)}");
                            relativeRect = rel.Bbox;
                        }
                        e.Bbox = BoxTransformOps.Apply(e.Bbox, transform, job.SourceW, job.SourceH, relativeRect);
                    }
                    if (Num(item, "z") is { } z) e.Z = (int)z;
                    if (ShapeArg(item) is { } shape) e.Shape = shape;
                    if (Str(item, "text") is { } txt) e.Text = txt;
                    if (RoleArg(item) is { } role) e.Role = role;
                    if (Str(item, "group") is { } grp) e.Group = grp;
                    RequireTextIfImageText(e);
                    updated++;
                    changed = true;
                }
                if (updated > 0) noteParts.Add($"改 {updated}");
                if (StaleSummary(job).Count is > 0 and var staleCount) noteParts.Add($"{staleCount} 个元素的旧抠图因改框作废");
            }

            if (ops.TryGetProperty("remove", out var rmEl) && rmEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var idEl in rmEl.EnumerateArray())
                {
                    var id = idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var n = job.Elements.RemoveAll(x => x.Id == id);
                    if (n == 0) throw new InvalidOperationException($"要删除的元素不存在: {id}。{ElementsHint(job)}");
                    removed += n;
                    changed = true;
                }
                if (removed > 0) noteParts.Add($"删 {removed}");
            }

            // 人工步骤声明（查漏/对齐框/层级）：只记录 agent 说做完了哪一步，不判断质量；顺序跳步不拒绝。
            if (ops.TryGetProperty("stageDone", out var sdEl) && sdEl.ValueKind != JsonValueKind.Null)
            {
                var stage = sdEl.ValueKind == JsonValueKind.String ? sdEl.GetString() : null;
                if (stage is not ("omission_check" or "align" or "layering"))
                    throw new InvalidOperationException("stageDone 只能是 omission_check（查漏）| align（对齐框）| layering（层级）");
                if (!job.StagesDeclared.Contains(stage)) job.StagesDeclared.Add(stage);
                noteParts.Add($"声明完成 {stage}");
                changed = true;
            }

            ValidateNewNames(job, touched);
            return changed;
        }, actor, "plan", note: string.Join("、", noteParts));

        PipeLog.Info(Module, $"plan {snap.Job.JobId}: {string.Join("、", noteParts)}");
        return result;
    }

    /// <summary>
    /// 用户在画布上拖动（平移）或缩放元素框：新矩形走 <see cref="Plan"/> 的 update 唯一入口（与 agent 改框同一规则，§18）——
    /// 所以按旧框切出的抠图照样判「已失效」、要重抠。位置与大小夹在原图范围内（框比原图大时贴左上 / 贴边），不越界。
    /// </summary>
    public UiSplitSnapshot MoveBox(UiSplitSnapshot snap, string elementId, int x, int y, int w, int h, string actor)
    {
        var e = snap.Job.Elements.FirstOrDefault(el => el.Id == elementId)
            ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(snap.Job)}");
        var nw = Math.Min(w, snap.Job.SourceW);
        var nh = Math.Min(h, snap.Job.SourceH);
        var nx = Math.Max(0, Math.Min(x, snap.Job.SourceW - nw));
        var ny = Math.Max(0, Math.Min(y, snap.Job.SourceH - nh));
        if (nx == e.Bbox.X && ny == e.Bbox.Y && nw == e.Bbox.W && nh == e.Bbox.H) return snap; // 没动：不写、不播事件
        var ops = JsonSerializer.SerializeToElement(new
        {
            update = new[] { new { id = elementId, bbox = new { x = nx, y = ny, w = nw, h = nh } } },
        });
        return Plan(snap, ops, actor);
    }

    /// <summary>
    /// 本次新增/改名的元素名校验：不得是保留图层名（原图/工作底图），且在作业内唯一（图层按名字对应元素）。
    /// 只查 touched 里的元素；存量作业里的历史重名不挡无关改动。
    /// </summary>
    static void ValidateNewNames(UiSplitJob job, IEnumerable<UiSplitElement> touched)
    {
        foreach (var e in touched)
        {
            if (e.Name is Media.LayerDocOps.SplitOriginalLayerName or Media.LayerDocOps.SplitWorkingBaseLayerName)
                throw new InvalidOperationException(
                    $"元素 {e.Id} 的名字「{e.Name}」是保留图层名，换一个名字");
            if (job.Elements.FirstOrDefault(o => !ReferenceEquals(o, e) && o.Name == e.Name) is { } other)
                throw new InvalidOperationException(
                    $"元素 {e.Id} 与 {other.Id} 同名「{e.Name}」：图层按名字对应元素，同一作业里元素名必须唯一");
        }
    }

    /// <summary>图片字（art_text）必须登记逐字原文 text；普通文字不抠图，原文可选。</summary>
    static void RequireTextIfImageText(UiSplitElement e)
    {
        if (CutoutPromptRules.IsImageTextCategory(e.Category) && string.IsNullOrWhiteSpace(e.Text))
            throw new InvalidOperationException(
                $"图片字元素 {e.Id}（{e.Name}）必须登记逐字原文 text（多行用 \\n）：抠图提示词要逐字包含它");
    }

    /// <summary>
    /// 抠图提示词硬规则（人手与 agent 同一入口，§18，在任何提交与通道检查之前）：
    /// 1) 抠图提示词不得为空白（点名元素；移除提示词可空）；
    /// 2) 普通文字（text/dynamic_text/dynamic_number）不抠图：拒绝并指向「移除 → 文字图层」路线；
    /// 3) 图片字（art_text）的抠图提示词必须逐字包含原文的每一行（不做字形近似/归一化）。
    /// </summary>
    static void ValidateExtractPrompts(UiSplitJob job, IReadOnlyList<ExtractItem> items)
    {
        var byId = job.Elements.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var item in items)
        {
            var e = byId.TryGetValue(item.ElementId, out var found)
                ? found
                : throw new InvalidOperationException($"元素不存在: {item.ElementId}。{ElementsHint(job)}");
            if (CutoutPromptRules.IsBlank(item.Prompt))
                throw new InvalidOperationException(
                    $"元素 {e.Id}（{e.Name}）的抠图提示词为空：要写清抠的是什么（如「金币形状的圆形图标」）；移除提示词才可以留空");
            if (CutoutPromptRules.IsPlainTextCategory(e.Category))
                throw new InvalidOperationException(
                    $"{e.Id} 是普通文字，不抠图：先用 ui_split_edit 把它从底图上移除（prompt 空），再用 ui_split_text 建文字图层");
            if (!CutoutPromptRules.IsImageTextCategory(e.Category)) continue;
            // RequireTextIfImageText 已在清单写入时保证有原文；这里只做逐行包含检查。
            var missing = CutoutPromptRules.MissingTextLines(e.Text!, item.Prompt!);
            if (missing.Count > 0)
                throw new InvalidOperationException(
                    $"{e.Id} 是文字元素，抠图提示词要写出「{string.Join("」「", missing)}」，如：白色带深色描边的文字「{missing[0]}」");
        }
    }

    /// <summary>读 shape 字段：缺省 null；给了但不是 rect|ellipse = 明确报错（不静默当方框）。</summary>
    internal static string? ShapeArg(JsonElement el)
    {
        if (!el.TryGetProperty("shape", out var s) || s.ValueKind == JsonValueKind.Null) return null;
        var v = s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        if (!BboxMask.IsShape(v))
            throw new InvalidOperationException("shape 只能是 rect（方框，缺省）| ellipse（圆形：框内切椭圆）");
        return v;
    }

    /// <summary>
    /// 读 category 字段：缺省 null（add 落 other、update 不改）；给了但不在 <see cref="ElementCategories"/> 里 = 明确报错，
    /// 不静默落库（落库后会被 CutoutPromptRules/UiSplitRoles 按错的分类处理，例如文字被当图片抠）。
    /// </summary>
    public static string? CategoryArg(JsonElement el)
    {
        if (!el.TryGetProperty("category", out var c) || c.ValueKind == JsonValueKind.Null) return null;
        var v = c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (!ElementCategories.IsKnown(v))
            throw new InvalidOperationException(
                $"category 只能是 {string.Join(" | ", ElementCategories.All)}（收到 {(v != null ? $"\"{v}\"" : KindName(c))}；含义见 skill ref/02-element-categories.md）");
        return v;
    }

    /// <summary>读 role 字段：缺省 null（按 category 推断）；给了但不是合法角色 = 明确报错，不静默当 control。</summary>
    internal static string? RoleArg(JsonElement el)
    {
        if (!el.TryGetProperty("role", out var r) || r.ValueKind == JsonValueKind.Null) return null;
        var v = r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        if (!UiSplitRoles.IsRole(v))
            throw new InvalidOperationException(
                $"role 只能是 {string.Join(" | ", UiSplitRoles.All)}（glyph=字形 / icon=图标 / plate=底板 / control=整块 / subject=主体 / background=背景）");
        return v;
    }

    // ─────────────────────────── 抠图提交 ───────────────────────────

    /// <summary>
    /// 一个元素的抠图入参。Prompt = 抠图提示词（抠出来的是什么，进 CutoutPrompt）；
    /// RemovePrompt = 移除提示词（底图上这块怎么移除：空=纯移除，非空=按描述重画这块，进 Prompt）。两段分别记录。
    /// </summary>
    public sealed record ExtractItem(string ElementId, string? Prompt, string? RemovePrompt = null);

    /// <summary>提交结果。BackgroundVariantId = 实际送入的底图（被覆盖过则是自动拼好的快照输入）；ErasureNote 非空 = 告知性提醒。</summary>
    /// <summary>
    /// 智能重建的提交结果。RebuildId 非空 = 智能重建已开始：TaskId 是移除链第一步的任务号，x 的抠图要等整条链完成后才提交（见 <see cref="UiSplitRebuild"/>）；
    /// RebuildSteps = 移除链上元素的 id（按执行顺序）。
    /// </summary>
    public sealed record ExtractSubmission(string ElementId, string TaskId, string BackgroundVariantId, string? ErasureNote = null,
        string? RebuildId = null, IReadOnlyList<string>? RebuildSteps = null);

    /// <summary>智能重建的移除链上一项的移除提示词（空 = 纯移除）。</summary>
    public sealed record RebuildRemoval(string ElementId, string? RemovePrompt = null);

    /// <summary>被抹记录：未做元素的 bbox 与某个已采用元素的贴回范围相交。At = 那次采用的时刻（排序用）。</summary>
    public sealed record ErasureRecord(string ElementId, string Name, string At, UiSplitBbox Rect);

    /// <summary>
    /// 抠元素（编辑器「AI 移除拆图」的任务角色）：**一个元素一个独立任务**，一次调用可提交一批。
    /// 先后约束在这里校验（几何判断，不看图）：
    /// - 从顶往下：凡 bbox 相交、层级更高、还是 todo 的元素都挡着它——拒绝并点名；
    /// - 同批元素框（自身 bbox）不重叠才放行，重叠拒绝并点名是哪两个（只看元素自身框，不按工作流裁剪外扩）；
    /// - removeCropExpand / cutoutCropExpand 可按调用覆盖两条工作流链的四边系数，省略时保留模板值。
    /// </summary>
    public IReadOnlyList<ExtractSubmission> Extract(
        UiSplitSnapshot snap, IReadOnlyList<ExtractItem> items, string actor,
        double? removeCropExpand = null, double? cutoutCropExpand = null,
        IReadOnlyList<RebuildRemoval>? rebuildRemovals = null)
    {
        RequireRunning(snap.Job);
        if (items.Count == 0)
            throw new InvalidOperationException("elements 必填（至少一个元素）");
        ValidateExtractPrompts(snap.Job, items);
        if (_tasks == null || _providerConfig == null || _assets == null)
            throw new InvalidOperationException("任务通道未装配，无法提交抠图任务" + DeployIssue);

        var (provider, model, roleErr) = _providerConfig.ResolveForTask(RemoveSplitRole);
        if (provider == null || model == null)
            throw new InvalidOperationException(roleErr ?? $"任务角色 '{RemoveSplitRole}' 未解析出模型");
        ValidateCropExpand("removeCropExpand", removeCropExpand, model.Capabilities.CropExpandRange);
        ValidateCropExpand("cutoutCropExpand", cutoutCropExpand, model.Capabilities.CropExpandRange);

        var job = snap.Job;
        var bgVariant = CurrentBackground(job);
        var bgBytes = LoadVariantOrThrow(bgVariant, "底图");
        var dims = ReadDims(bgBytes);

        var byId = job.Elements.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var boxes = new List<(UiSplitElement Element, BboxMask.Box Box)>();
        foreach (var item in items)
        {
            var e = byId.TryGetValue(item.ElementId, out var found)
                ? found
                : throw new InvalidOperationException($"元素不存在: {item.ElementId}。{ElementsHint(job)}");
            // 重抠：已采用的元素可以再抠一次（抠错要重来），输入自动取它采用前的快照。
            var redo = e.State == UiSplitJob.StateDone && e.Accepted != null;
            if (e.State != UiSplitJob.StateTodo && !redo)
                throw new InvalidOperationException($"元素 {e.Id}（{e.Name}）已是 {e.State}，不能重复提交");

            // 从顶往下：上层还没拿走，下层不能抠。
            var blockers = job.Elements
                .Where(o => o.Id != e.Id && o.Z > e.Z && o.State == UiSplitJob.StateTodo
                            && new BboxMask.Box(o.Bbox.X, o.Bbox.Y, o.Bbox.W, o.Bbox.H)
                                .Intersects(new BboxMask.Box(e.Bbox.X, e.Bbox.Y, e.Bbox.W, e.Bbox.H)))
                .ToList();
            if (blockers.Count > 0)
                throw new InvalidOperationException(
                    $"元素 {e.Id}（{e.Name}）被上层挡着，必须先处理上层再抠（从顶往下）：" +
                    string.Join("、", blockers.Select(b => $"{b.Id}（{b.Name}，z={b.Z}）")));

            boxes.Add((e, new BboxMask.Box(e.Bbox.X, e.Bbox.Y, e.Bbox.W, e.Bbox.H)));
        }

        // 同批：元素框（自身 bbox）重叠 = 框套内容之类，只能从顶往下分开提交（上面的挡路校验已覆盖上层仍是 todo 的情形，这里再兜一道并点名）。
        // **例外（2026-11-26）**：同一个拆分组（Group 相同）内的元素允许重叠——它们是同一个按钮拆出来的
        // 底板/图标/文字，本来就共用一片区域，按「从顶往下」逐个拿走反而拆不出来。
        for (var i = 0; i < boxes.Count; i++)
        {
            for (var j = i + 1; j < boxes.Count; j++)
            {
                if (!FramesOverlap(boxes[i].Box, boxes[j].Box)) continue;
                var ga = boxes[i].Element.Group;
                var gb = boxes[j].Element.Group;
                if (!string.IsNullOrEmpty(ga) && string.Equals(ga, gb, StringComparison.Ordinal)) continue;
                throw new InvalidOperationException(
                    $"同批元素的框重叠（框套内容之类），请按从顶往下分开提交：{boxes[i].Element.Id}（{boxes[i].Element.Name}）与 " +
                    $"{boxes[j].Element.Id}（{boxes[j].Element.Name}）。" +
                    "如果它们本来就是同一个按钮拆出来的（底板/图标/文字），请给这几件设同一个 group，组内允许重叠");
            }
        }

        // 智能重建：正在重建中的元素不许再抠；仅当调用方显式传入 rebuildRemovals 时才校验并进入智能重建移除链。
        foreach (var (element, _) in boxes)
        {
            if (job.Rebuilds.Any(r => r.ElementId == element.Id && r.Status == UiSplitRebuild.StatusRunning))
                throw new InvalidOperationException($"元素 {element.Id}（{element.Name}）正在智能重建中，等它的移除链完成后再抠");
        }
        var rebuildChain = ValidateRebuildRemovals(job, boxes.Select(b => b.Element).ToList(), items.Count, rebuildRemovals);

        // 与作业里仍在进行中的任务（元素尝试 + 作业级尝试）的框不重叠：否则两边采用时会互相挖坏。判定同上（只看元素自身框）。
        var inFlight = InFlightRanges(job, dims.W, dims.H);
        foreach (var (element, box) in boxes)
        {
            foreach (var hit in inFlight)
            {
                if (!FramesOverlap(box, hit.Range)) continue;
                throw new InvalidOperationException(
                    $"元素 {element.Id}（{element.Name}）的框与在途任务 {hit.TaskId}（{hit.Label}）重叠，" +
                    "会互相覆盖；等它完成或失败后再提交");
            }
        }

        // 工作流遮罩的元素框外扩（热生效：提交时现读 remove_split 模型配置；缺失用代码缺省）。负值明确报错，不当 0 凑。
        var growPx = model.Capabilities.MaskGrowPxDefault ?? DefaultMaskGrowPx;
        if (growPx < 0) throw new InvalidOperationException($"遮罩外扩像素不能为负: {growPx}（配置 maskGrowPxDefault）");

        // 智能重建：移除链非空 → 先逐个移除出重建画面，再由推进回调对 x 提交抠图（见 UiSplitService.Rebuild.cs）。
        if (rebuildChain.Count > 0)
        {
            return StartRebuild(snap, boxes[0].Element, items[0], rebuildChain, rebuildRemovals!,
                growPx, removeCropExpand, cutoutCropExpand, actor);
        }

        var cropMask = CropRestoreOf();
        var submissions = new List<ExtractSubmission>();
        foreach (var (element, box) in boxes)
        {
            var item = items.First(x => x.ElementId == element.Id);
            // 输入：永远是当前底图；只有「重抠一个已采用的元素」时，撤销它自己贴过的像素（见 ExtractInput）。
            var (inputVariant, inputBytes, erasers) = ExtractInput(job, element, bgVariant, bgBytes);
            var request = BuildRemoveSplitRequest(job, element, box, growPx, item.Prompt, item.RemovePrompt, model,
                inputBytes, dims, cropMask, removeCropExpand, cutoutCropExpand);
            var taskId = _tasks.SubmitImageTaskWithRole(
                provider, model, RemoveSplitRole, request,
                job.ScreenId, job.ScreenId,
                new[] { inputVariant },
                secret: SplitSecretFor(provider, job));

            submissions.Add(new ExtractSubmission(element.Id, taskId, inputVariant, ErasureNote(element, erasers)));
        }

        // 逐个登记尝试（一次 CAS，写全部）。
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Mutate(job.ScreenId, job.JobId, m =>
        {
            foreach (var sub in submissions)
            {
                var e = m.Elements.First(x => x.Id == sub.ElementId);
                e.Attempts.Add(new UiSplitAttempt
                {
                    Seq = e.Attempts.Count + 1,
                    Op = "extract",
                    TaskId = sub.TaskId,
                    MaskGrowPx = growPx,
                    // 记提交时送进工作流的那份框/形状（boxes 是遮罩渲染时用的快照），不读 m 里可能已被并发 plan 改过的值。
                    FrameAtSubmit = BoxToBbox(boxes.First(b => b.Element.Id == sub.ElementId).Box),
                    ShapeAtSubmit = boxes.First(b => b.Element.Id == sub.ElementId).Element.Shape,
                    RemoveCropExpand = removeCropExpand,
                    CutoutCropExpand = cutoutCropExpand,
                    SourceVariantId = sub.BackgroundVariantId,
                    At = now,
                    Note = Trunc(items.First(x => x.ElementId == sub.ElementId).Prompt!, 80),
                });
            }
            return true;
        }, actor, "extract", note: $"提交 {submissions.Count} 个抠图任务: {string.Join("、", submissions.Select(s => $"{s.ElementId}→{s.TaskId}"))}");

        PipeLog.Info(Module,
            $"extract {job.JobId}: {submissions.Count} 个任务（bg={bgVariant}, " +
            $"cropExpand=移除:{CropExpandLogValue(removeCropExpand)}/抠图:{CropExpandLogValue(cutoutCropExpand)}）");
        return submissions;
    }

    /// <summary>蒙版外扩系数的区间校验（单源：拆 UI 抠图与编辑器 remove-split 路由共用，§18）。
    /// null 值放行（=不传，模板值生效）；模型未声明区间时给了值 = 拒绝。</summary>
    internal static void ValidateCropExpand(string name, double? value, NumberKnobRange? range)
    {
        if (value == null) return;
        if (range == null)
            throw new InvalidOperationException($"当前移除拆图模型未声明 cropExpandRange，不能设置 {name}");
        if (value < range.Min || value > range.Max)
            throw new InvalidOperationException(
                $"参数 {name}={value.Value.ToString(CultureInfo.InvariantCulture)} 超出区间 " +
                $"[{range.Min.ToString(CultureInfo.InvariantCulture)}, {range.Max.ToString(CultureInfo.InvariantCulture)}]");
    }

    static string CropExpandLogValue(double? value)
        => value?.ToString(CultureInfo.InvariantCulture) ?? "模板";

    // ─────────────────────────── 被抹记录 / 采用前快照（自动，工具层不暴露） ───────────────────────────

    /// <summary>
    /// 被抹记录：未做元素的 bbox 与哪些已采用元素的贴回范围相交（排除自己），按采用时刻先后排。
    /// 已做/已放弃的元素不算（它们不再需要底图上的那块）。
    /// </summary>
    public static IReadOnlyList<ErasureRecord> ErasedBy(UiSplitJob job, UiSplitElement x)
    {
        var result = new List<ErasureRecord>();
        if (x.State != UiSplitJob.StateTodo) return result;
        var box = new BboxMask.Box(x.Bbox.X, x.Bbox.Y, x.Bbox.W, x.Bbox.H);
        foreach (var o in job.Elements)
        {
            if (o.Id == x.Id || o.Accepted?.Rect is not { } r || r.W <= 0 || r.H <= 0) continue;
            if (!new BboxMask.Box(r.X, r.Y, r.W, r.H).Intersects(box)) continue;
            result.Add(new ErasureRecord(o.Id, o.Name, o.Accepted.At, r));
        }
        return result.OrderBy(e => e.At, StringComparer.Ordinal).ToList();
    }

    // ─────────────────────────── 改框失效（派生判定，§18 唯一入口） ───────────────────────────

    /// <summary>
    /// 一次尝试是否因元素改框/改形状而作废：抠图（op=extract）与切片重绘（op=sheet）都按提交时的框与形状裁，
    /// 之后元素的框或形状与那份快照不一致，产物就是按旧框切的，不能再当这个元素的结果。
    /// 作废 = 现算，不存标记（改回原值即自动恢复，也不会出现「标记与框不同步」）。
    /// 返回 null = 没作废（或无从判定：其它尝试、老作业缺快照）；否则是给人/agent 看的原因。
    /// </summary>
    public static string? StaleReason(UiSplitElement e, UiSplitAttempt a)
    {
        if (a.Op is not ("extract" or "sheet") || a.FrameAtSubmit is not { } f) return null;
        var frameChanged = f.X != e.Bbox.X || f.Y != e.Bbox.Y || f.W != e.Bbox.W || f.H != e.Bbox.H;
        var shapeChanged = a.ShapeAtSubmit != null && !string.Equals(a.ShapeAtSubmit, e.Shape, StringComparison.Ordinal);
        if (!frameChanged && !shapeChanged) return null;
        var parts = new List<string>();
        if (frameChanged) parts.Add($"框 {f.X},{f.Y},{f.W}x{f.H} → {e.Bbox.X},{e.Bbox.Y},{e.Bbox.W}x{e.Bbox.H}");
        if (shapeChanged) parts.Add($"形状 {a.ShapeAtSubmit} → {e.Shape}");
        var what = a.Op == "sheet" ? "切片重绘" : "抠图";
        // 措辞按操作类型分开：抠图仍指向 ui_split_extract（既有工具链与提示词都按这句话读）。
        var fix = a.Op == "sheet" ? "必须重提一批" : "必须用 ui_split_extract 重抠";
        return $"{e.Id}（{e.Name}）第 {a.Seq} 次{what}是按旧框切的（{string.Join("，", parts)}），框改了结果作废，{fix}";
    }

    /// <summary>元素当前采用的那次尝试若已因改框作废，返回原因（该元素的落层是按旧框切的，需重抠）；没采用/没作废 null。</summary>
    public static string? StaleAcceptedReason(UiSplitElement e)
        => e.State == UiSplitJob.StateDone && e.Accepted is { } acc
           && e.Attempts.FirstOrDefault(a => a.Seq == acc.Seq) is { } a
            ? StaleReason(e, a)
            : null;

    /// <summary>作业里所有「有作废尝试、且最近一次尝试就是作废的 / 已采用的落层作废」的元素原因（plan 改框后回给 agent 看）。</summary>
    public static IReadOnlyList<string> StaleSummary(UiSplitJob job)
    {
        var result = new List<string>();
        foreach (var e in job.Elements)
        {
            if (e.State == UiSplitJob.StateAbandoned) continue;
            var reason = StaleAcceptedReason(e) ?? (e.LastAttempt is { } last ? StaleReason(e, last) : null);
            if (reason != null) result.Add(reason);
        }
        return result;
    }

    /// <summary>被抹提醒（告知性，不拒绝）：说明输入是当前底图（那块已被上层清掉，不会自动带回），并指引正确做法。无被抹则 null。</summary>
    public static string? ErasureNote(UiSplitElement x, IReadOnlyList<ErasureRecord> erasers)
    {
        if (erasers.Count == 0) return null;
        var list = string.Join("、", erasers.Select(r =>
            $"{r.ElementId}（{r.Name}）贴回范围 {r.Rect.X},{r.Rect.Y},{r.Rect.W}x{r.Rect.H}"));
        return $"{x.Id}（{x.Name}）所在区域已被 {list} 采用时用移除结果覆盖过；" +
               "输入是当前底图（那块已被上层清掉，不会自动带回）。" +
               $"若 {x.Id} 本身要保留：重抠抹掉它的那个元素（工具会按开工原图智能重建这块），移除提示词写明保留 {x.Id}。mode=background 可看现状。";
    }

    /// <summary>元素采用前的底图（采用记录必须带它）。缺失 = 明确报错（老作业），不推断、不拿当前底图凑数。</summary>
    static string BeforeOf(UiSplitElement x)
        => x.Accepted?.BeforeBackgroundVariantId is { Length: > 0 } before
            ? before
            : throw new InvalidOperationException(
                $"元素 {x.Id}（{x.Name}）的采用记录缺少采用前底图（老作业），无法判定它改过哪些像素、无法智能重建，如实报错，请重新开工或人工处理；不拿当前底图凑数。");

    /// <summary>元素采用产出的底图（采用记录必须带它）。缺失 = 明确报错（老作业），不拿快照整块盖回。</summary>
    static string AfterOf(UiSplitElement x)
        => x.Accepted?.AfterBackgroundVariantId is { Length: > 0 } after
            ? after
            : throw new InvalidOperationException(
                $"元素 {x.Id}（{x.Name}）的采用记录缺少采用后底图（老作业），无法判定它改过哪些像素、无法智能重建，如实报错，请重新开工或人工处理；不拿当前底图凑数。");

    /// <summary>
    /// 移除链 chain(x)：作业里 k≠x、Accepted.Rect 非空、k.Z &gt; x.Z（压在 x 上）、k.Bbox 与 x.Bbox 相交的元素。
    /// 顺序 = Z 降序，同 Z 按采用时刻升序（只取直接压在 x 上的，不递归）。智能重建时这些要先按原图之上的顺序移除。
    /// </summary>
    static IReadOnlyList<UiSplitElement> RebuildChain(UiSplitJob job, UiSplitElement x)
    {
        var xBox = BoxOf(x.Bbox);
        return job.Elements
            .Where(k => k.Id != x.Id
                        && k.Accepted is { Rect: { W: > 0, H: > 0 } }
                        && k.Z > x.Z
                        && BoxOf(k.Bbox).Intersects(xBox))
            .OrderByDescending(k => k.Z)
            .ThenBy(k => k.Accepted!.At, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 智能重建窗口：x 与移除链各元素的框，各自按 max(W,H) 外扩后的并集外接框；ClampTo 画布由调用方处理。
    /// </summary>
    static BboxMask.Box RebuildWindow(UiSplitElement x, IReadOnlyList<UiSplitElement> chain)
    {
        static BboxMask.Box Grown(UiSplitBbox b)
        {
            var box = BoxOf(b);
            return box.Inflate(Math.Max(box.W, box.H));
        }
        var union = Grown(x.Bbox);
        foreach (var k in chain)
        {
            var g = Grown(k.Bbox);
            var left = Math.Min(union.X, g.X);
            var top = Math.Min(union.Y, g.Y);
            var right = Math.Max(union.Right, g.Right);
            var bottom = Math.Max(union.Bottom, g.Bottom);
            union = new BboxMask.Box(left, top, right - left, bottom - top);
        }
        return union;
    }

    /// <summary>
    /// 智能重建遮挡者：作业里 k≠x、不在移除链内、Accepted.Rect 非空、k.Z ≥ x.Z（同层及更高层），且 k 的采用范围与窗口相交。
    /// 更低层的元素与 x 自己不进来——它们按原图出现（这正是下面被抠走的按钮/底板要体现出来的原因）。
    /// 按采用时刻升序返回。
    /// </summary>
    static IReadOnlyList<UiSplitElement> RebuildOccluders(UiSplitJob job, UiSplitElement x,
        IReadOnlyList<UiSplitElement> chain, BboxMask.Box window)
    {
        var chainIds = chain.Select(k => k.Id).ToHashSet();
        return job.Elements
            .Where(k => k.Id != x.Id
                        && !chainIds.Contains(k.Id)
                        && k.Accepted is { Rect: { W: > 0, H: > 0 } } kAcc
                        && k.Z >= x.Z
                        && BoxOf(kAcc.Rect!).Intersects(window))
            .OrderBy(k => k.Accepted!.At, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 智能重建画面（重抠已采用元素的输入起点）：窗口内按开工原图重建，同层/更高层已采用元素保持它们已移除的样子（<see cref="BackgroundPatch.SmartRebuild"/>）。
    /// 无移除链时它就是抠图输入；有移除链时它是第一步移除的输入，链上元素再依次移除（见 UiSplitService.Rebuild.cs）。
    /// </summary>
    byte[] SmartRebuildInput(UiSplitJob job, UiSplitElement x, byte[] currentBytes, IReadOnlyList<UiSplitElement> chain)
    {
        var original = LoadVariantOrThrow(job.SourceVariantId, "开工原图");
        var window = RebuildWindow(x, chain);
        var occluderElements = RebuildOccluders(job, x, chain, window);
        var occluders = occluderElements
            .Select(m => (LoadVariantOrThrow(BeforeOf(m), "遮挡者采用前底图"), LoadVariantOrThrow(AfterOf(m), "遮挡者采用后底图")))
            .ToList();
        var rebuilt = BackgroundPatch.SmartRebuild(currentBytes, original, occluders, window);
        PipeLog.Info(Module,
            $"recut {job.JobId} {x.Id}: 智能重建输入（素材取开工原图；遮挡者 {string.Join("、", occluderElements.Select(m => m.Id))}）");
        return rebuilt;
    }

    /// <summary>
    /// 提交时送进工作流的输入底图变体（尝试上记录的 SourceVariantId）。老记录缺失 = 明确报错（不拿当前底图凑数）。
    /// </summary>
    static string InputVariantOf(UiSplitAttempt attempt)
        => attempt.SourceVariantId ?? throw new InvalidOperationException(
            $"尝试 {attempt.TaskId} 缺少提交时的输入底图记录（老作业），无法按工作流改动搬运，如实报错，请重新抠图/编辑。");

    /// <summary>
    /// 元素参照裁片的变体（单源：面板行缩略图 / 展开第一格、compare 第一格都由它出）。
    /// 有尝试 = 最近一次送进工作流的尝试的输入底图（模型当时看到的样子，重抠时是拼了快照的输入）；
    /// 没有尝试 = 当前工作底图（上层已拿走后露出的样子）。组件切片没送进工作流，跳过。
    /// 老记录缺输入底图 = null（如实不给，不拿当前底图冒充）；当前底图不可得（草稿已收工/丢弃）且无尝试 = null。
    /// </summary>
    static string? RefVariantOf(UiSplitElement e, string? currentBackground)
    {
        var last = e.Attempts.LastOrDefault(a => a.Op != "component" && !string.IsNullOrEmpty(a.SourceVariantId));
        return last == null ? currentBackground : last.SourceVariantId;
    }

    /// <summary>三方比较搬运的外接框；工作流结果相对输入没有任何改动 = 没有可搬的像素，如实报错（不整张替换，不拿空框继续）。</summary>
    static BboxMask.Box RequireChanged(BboxMask.Box? changed, UiSplitAttempt attempt)
        => changed ?? throw new InvalidOperationException(
            $"任务 {attempt.TaskId} 的结果相对它的输入没有改动，没有可搬动的像素，如实报错，请检查提示词或重新提交。");

    /// <summary>
    /// 邻居框（发给工作流的遮罩要挖掉的对象）：作业内除自己外的全部元素自身框（不外扩）。是否真挖由 BboxMask.RenderCarved 按相交判定。
    /// </summary>
    static IReadOnlyList<BboxMask.Box> NeighbourBoxes(UiSplitJob job, string selfId)
        => job.Elements.Where(o => o.Id != selfId).Select(o => BoxOf(o.Bbox)).ToList();

    /// <summary>元素的贴回口径（GH_CropRestore 百分比 + 元素形状 + 工作流遮罩外扩像素）。</summary>
    PasteShape PasteShapeOf(UiSplitElement x, CropRestoreMask mask, int maskGrowPx)
        => PasteShape.Of(BoxOf(x.Bbox), x.Shape == BboxMask.ShapeEllipse, mask, maskGrowPx);

    /// <summary>
    /// 读工作流模板里 GH_CropRestore 的遮罩口径（单源 = 模板；口径随拆 UI 的 remove_split 模型走，与 providers 一致）。
    /// splitChannel=cloud 时角色解析到魔搭 API 拆图条目，没有工作流模板可读——贴回口径取
    /// 魔搭拆图引擎（<see cref="Providers.ModelScopeSplit"/>）的 GH_CropRestore 模板常量（扩展 4% / 羽化 5%，
    /// 与本地模板 #212/#252 同值，engine.py 同源）。读不到（未装配仓库根 / 本地模板缺失 / 节点口径不一致）= 明确报错，不拿默认值凑数。
    /// </summary>
    CropRestoreMask CropRestoreOf()
    {
        if (_cropRestoreSource == null)
            throw new InvalidOperationException("拆 UI 未装配 GH_CropRestore 遮罩口径（工作流模板），无法贴回，如实报错不兜底" + DeployIssue);
        return _cropRestoreSource();
    }

    /// <summary>
    /// 生产装配：从 remove_split 角色解析出的模型模板（config/comfyui_workflows/&lt;modelId&gt;.json）读 GH_CropRestore 口径。
    /// 读不到 = 明确报错（不拿默认值凑数）。
    /// </summary>
    public static CropRestoreMask ReadRemoveSplitCropRestore(string repoRoot, ProviderConfigBundle? providerConfig)
    {
        if (string.IsNullOrEmpty(repoRoot) || providerConfig == null)
            throw new InvalidOperationException("拆 UI 未装配仓库根或模型配置，无法读 GH_CropRestore 遮罩口径" + DeployIssue);
        var (_, model, err) = providerConfig.ResolveForTask(RemoveSplitRole);
        if (model == null) throw new InvalidOperationException(err ?? $"任务角色 '{RemoveSplitRole}' 未解析出模型");
        var path = Path.Combine(repoRoot, "config", "comfyui_workflows", model.Id + ".json");
        if (!File.Exists(path)) throw new InvalidOperationException($"工作流模板不存在: {path}" + DeployIssue);
        var wf = ComfyUiShared.LoadWorkflowTemplate(path);
        return ComfyUiShared.ReadCropRestoreMask(wf)
            ?? throw new InvalidOperationException($"工作流模板 {model.Id} 的 GH_CropRestore 遮罩扩展/羽化百分比读不出（缺失或两链不一致），如实报错");
    }

    /// <summary>拆图链提交的凭据解析入口（实例转发，作业不再带会话——本地单用户无凭据会话层）。</summary>
    ProviderSecret? SplitSecretFor(Provider provider, UiSplitJob job)
        => SecretFor(provider, _providerConfig);

    /// <summary>
    /// 生成类提交的**唯一凭据入口**（§18，本地单用户版）：
    /// - provider 免鉴权（keyEnvVar 空，本地 ComfyUI）→ null；
    /// - 其余取 bundle env（.env，运营者自己的 key）；取不到 = null，由提交方按「缺 API key」如实报错。
    ///
    /// 为什么在这里取 env、不交 TaskRegistry 缺省：`TaskRegistry.Submit`（普通生图走的同步通道）
    /// **不读** env，`SubmitImageTaskWithRole` 才读——两条提交通道行为不一致，路由层各写一份
    /// `?? ResolveSecret(...)` 又成了两套规则（§18）。凭据解析收在本方法一处，两条通道都拿到同一个 secret。
    /// </summary>
    internal static ProviderSecret? SecretFor(Provider provider, ProviderConfigBundle? cfg)
    {
        if (string.IsNullOrEmpty(provider.KeyEnvVar)) return null;
        if (cfg == null) return null;
        return ProviderConfigLoader.ResolveSecret(provider, cfg.Env);
    }

    // ─────────────────────────── agent 强验证：采用前必须先看过（§18 唯一判定在这里） ───────────────────────────

    /// <summary>调用方是不是 agent（actor 形如 agent:builtin / agent:mcp）。强验证只约束 agent；人手编辑器路径（actor 非 agent:）不受限。</summary>
    static bool IsAgentActor(string actor) => !string.IsNullOrEmpty(actor) && actor.StartsWith(AgentActorPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 采用前的看过校验（仅 agent）：被采用的那次尝试必须自己身上记着 ViewedAt（compare 展示的正是它的抠图产物）；
    /// 组件切片则要求组件记录上有 ViewedAt（mode=components 看过它）。别的尝试的查看记录不顶替。
    /// </summary>
    static void RequireViewedBeforeAdopt(UiSplitJob job, UiSplitElement element, UiSplitAttempt attempt, string actor)
    {
        if (!IsAgentActor(actor)) return;
        if (attempt.Op == "component")
        {
            if (job.Components.FirstOrDefault(c => c.VariantId == attempt.VariantId) is { ViewedAt: not null }) return;
            throw new InvalidOperationException(
                $"{element.Id} 的组件切片 {attempt.VariantId} 还没看过：先 ui_split_view mode=components 看这张切图（确认看到了这个组件），确认后再采用");
        }
        if (attempt.ViewedAt != null) return;
        throw new InvalidOperationException(
            $"{element.Id} 第 {attempt.Seq} 次抠图结果还没看过：先 ui_split_view mode=compare elementId={element.Id}（看这一次），确认后再采用");
    }

    /// <summary>compare 看的抠图产物属于哪次尝试：登记的组件变体，或 remove_split 任务回执的抠图变体（[1]）。对不上 null。</summary>
    int? AttemptSeqProducing(UiSplitElement e, string cutoutVariant)
    {
        foreach (var a in e.Attempts)
        {
            if (a.VariantId == cutoutVariant) return a.Seq;
            if (string.IsNullOrWhiteSpace(a.TaskId)) continue;
            var rec = _tasks?.Get(a.TaskId)?.Record;
            if (rec == null || rec.Role != RemoveSplitRole || rec.ResultVariantIds.Length < 2) continue;
            if (string.Equals(rec.ResultVariantIds[1].ToString(), cutoutVariant, StringComparison.Ordinal)) return a.Seq;
        }
        return null;
    }

    /// <summary>agent 的 compare 展示：把「看过」记在它对应的那次尝试上（对不上任何尝试则不记，之后采用会被拒，如实）。</summary>
    void MarkCompareViewed(UiSplitSnapshot snap, UiSplitElement e, string cutoutVariant, string actor)
    {
        if (!IsAgentActor(actor)) return;
        if (AttemptSeqProducing(e, cutoutVariant) is not { } seq) return;
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Mutate(snap.Job.ScreenId, snap.Job.JobId, m =>
        {
            var target = m.Elements.First(x => x.Id == e.Id).Attempts.FirstOrDefault(a => a.Seq == seq);
            if (target == null || target.ViewedAt != null) return false;
            target.ViewedAt = now;
            return true;
        }, actor, "view", e.Id, $"compare 看过 {e.Id} 第 {seq} 次抠图结果");
    }

    /// <summary>agent 的 components 展示：把看过的组件记在切图记录上（按切图变体 + 框对位）。</summary>
    void MarkComponentsViewed(UiSplitSnapshot snap, string sheetVariantId,
        IReadOnlyList<BboxMask.Box> shown, string actor)
    {
        if (!IsAgentActor(actor) || shown.Count == 0) return;
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Mutate(snap.Job.ScreenId, snap.Job.JobId, m =>
        {
            var changed = false;
            foreach (var c in m.Components)
            {
                if (c.ViewedAt != null || c.SheetVariantId != sheetVariantId) continue;
                if (!shown.Any(b => b.X == c.Bounds.X && b.Y == c.Bounds.Y && b.W == c.Bounds.W && b.H == c.Bounds.H)) continue;
                c.ViewedAt = now;
                changed = true;
            }
            return changed;
        }, actor, "view", note: $"components 看过切图 {sheetVariantId} 的组件");
    }

    /// <summary>
    /// 抠图输入：永远是当前底图。唯一例外是「普通重抠一个已采用的元素」（未走显式智能重建链）：
    /// 一律直接返回该元素上次采纳前的底图快照（Accepted.Before，忠实按原始输入重跑移除链；缺失则明确报错），
    /// 领域冲突统一在采纳贴回工作背景图层时处理，不在提交侧自动升级成半屏智能重建。
    /// 被别的元素采用时抹掉过（erasedBy）但自己从未采用的，输入就是当前底图：下层被上层的正确移除补画是正常的，
    /// 不自动换快照（会把已挖掉的上层带回来）；这里只返回 erasers 作提示，指引改为「重抠抹掉它的那个元素」。
    /// </summary>
    (string VariantId, byte[] Bytes, IReadOnlyList<ErasureRecord> Erasers) ExtractInput(
        UiSplitJob job, UiSplitElement x, string currentVariant, byte[] currentBytes)
    {
        var erasers = ErasedBy(job, x);
        if (x.Accepted is not { Rect: { W: > 0, H: > 0 } } acc) return (currentVariant, currentBytes, erasers);

        var inputVariant = string.IsNullOrWhiteSpace(acc.BeforeBackgroundVariantId)
            ? throw new InvalidOperationException(
                $"元素 {x.Id} 缺少上次采纳前的底图快照（老作业），无法按原始输入重跑移除链；请先重建作业或重新开工。")
            : acc.BeforeBackgroundVariantId;
        PipeLog.Info(Module, $"extract {job.JobId} {x.Id}: 重扣，按上次采纳前的底图重跑（输入 {inputVariant}）");
        return (inputVariant, LoadVariantOrThrow(inputVariant, "上次采纳前的底图快照"), erasers);
    }

    /// <summary>
    /// 元素框重叠的唯一判定（只看元素自身 bbox，不外扩、不按工作流裁剪倍率）：同批提交、在途任务、编辑范围都调它（§18 一处）。
    /// 不重叠 = 放行；重叠 = 按从顶往下等既有规则处理。
    /// </summary>
    static bool FramesOverlap(BboxMask.Box a, BboxMask.Box b) => a.Intersects(b);

    static BboxMask.Box BoxOf(UiSplitBbox b) => new(b.X, b.Y, b.W, b.H);

    static UiSplitBbox BoxToBbox(BboxMask.Box b) => UiSplitBbox.From(b.X, b.Y, b.W, b.H);

    static BboxMask.Box? UnionBox(BboxMask.Box? a, BboxMask.Box? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        var left = Math.Min(a.Value.X, b.Value.X);
        var top = Math.Min(a.Value.Y, b.Value.Y);
        var right = Math.Max(a.Value.Right, b.Value.Right);
        var bottom = Math.Max(a.Value.Bottom, b.Value.Bottom);
        return new BboxMask.Box(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// 统一采纳贴回入口（不区分首采/二采/回采历史；抠图与移除彻底解耦，绝不按抠图产物 alpha 外扩裁切）：
    /// 1. 若本元素曾写过工作背景图层，先 <see cref="BackgroundPatch.UndoPatch"/> 平滑撤掉上次写入（有旧改动框时只扫旧框外扩 2px）并更新 <paramref name="beforeVariant"/>；
    /// 2. 严格按发图同源的移除外扩框（<paramref name="removeBox"/>，即移除链 <c>RemoveMask</c>）将模型返回的干净结果平滑贴回工作背景图层
    ///    （<c>weight = 1.0, threeWay: false</c>；窗外零扫描、窗内完全信任移除模型与 FinishRemove 的 FeatherMask）；
    /// 3. 对与本次改动外接框相交的所有其它已采纳元素（不按 Z 过滤楼层）调用 <see cref="BackgroundPatch.ProtectWorkingBackground"/>，
    ///    柔和保护当前干净的工作背景图层不被邻域误染。
    /// </summary>
    BackgroundPatch.PasteResult ApplyRemovalToBackground(
        UiSplitJob job, UiSplitElement element, byte[] bgBytes,
        byte[] inputBytes, byte[] patchBytes, byte[] cutoutBytes,
        BboxMask.Box layerBox, BboxMask.Box removeBox, ref string beforeVariant)
    {
        var workBgBytes = bgBytes;
        BboxMask.Box? undoneChanged = null;
        if (element.Accepted?.AfterBackgroundVariantId is { Length: > 0 } prevAfter
            && element.Accepted.BeforeBackgroundVariantId is { Length: > 0 } prevBefore)
        {
            var prevBeforeBytes = LoadVariantOrThrow(prevBefore, "该元素上次采纳前的底图快照");
            var prevAfterBytes = LoadVariantOrThrow(prevAfter, "该元素上次采纳后的底图快照");
            BboxMask.Box? prevWindow = UnionBox(
                element.Accepted.Rect is { W: > 0, H: > 0 } pr ? BoxOf(pr).Inflate(2) : null,
                element.Accepted.RemoveBox is { W: > 0, H: > 0 } prb
                    ? BoxOf(prb)
                    : (element.Accepted.LayerBox is { W: > 0, H: > 0 } plb ? BoxOf(plb) : null));
            var undone = BackgroundPatch.UndoPatch(bgBytes, prevBeforeBytes, prevAfterBytes, prevWindow);
            workBgBytes = undone.Image;
            undoneChanged = undone.Changed;
            if (undone.Changed != null)
                beforeVariant = SaveJobVariant(job, "uisu", undone.Image).ToString();
        }

        var pasted = BackgroundPatch.PasteChanged(workBgBytes, inputBytes, patchBytes,
            removeBox, static (_, _) => 1.0, threeWay: false);

        var dirtyBox = UnionBox(pasted.Changed, undoneChanged);
        if (dirtyBox == null) return pasted;

        var protectors = new List<BackgroundPatch.DomainProtector>();
        foreach (var other in job.Elements)
        {
            if (other.Id == element.Id || other.Accepted is not { Rect: { W: > 0, H: > 0 } } otherAcc) continue;
            BboxMask.Box? otherLayerBox = otherAcc.LayerBox is { W: > 0, H: > 0 } olb ? BoxOf(olb) : null;
            var otherRect = BoxOf(otherAcc.Rect!);
            var domainRect = otherLayerBox is { } lb
                ? lb.Inflate(BackgroundPatch.DefaultDomainProtectGrowPx)
                : otherRect;
            if (!domainRect.Intersects(dirtyBox.Value)) continue;
            byte[]? otherCutout = !string.IsNullOrWhiteSpace(otherAcc.CutoutVariantId)
                ? LoadVariantOrThrow(otherAcc.CutoutVariantId, $"已采纳元素 {other.Id} 的抠图产物")
                : null;
            protectors.Add(new BackgroundPatch.DomainProtector(otherCutout, otherLayerBox, otherRect));
        }

        if (protectors.Count > 0)
            return BackgroundPatch.ProtectWorkingBackground(
                bgBytes, workBgBytes, pasted.Image, dirtyBox.Value, cutoutBytes, layerBox, protectors);
        return pasted;
    }

    // ─────────────────────────── 整体提取切分 ───────────────────────────

    public sealed record SplitComponent(int Index, UiSplitBbox Bounds, string VariantId, long Area);

    public sealed record SplitResult(string SheetVariantId, int SheetW, int SheetH, IReadOnlyList<SplitComponent> Components);

    /// <summary>
    /// 把整体提取结果（一张透明背景多元素图）按透明连通域泛洪切开（线路二 A 档）。
    /// 只做像素搬运与登记：组件对应回哪个元素是 agent 看图的事。
    /// </summary>
    public SplitResult SplitSheet(UiSplitSnapshot snap, string sheetVariantId,
        int? alphaThreshold, int? minArea, int? padding, string actor)
    {
        RequireRunning(snap.Job);
        if (_assets == null) throw new InvalidOperationException("资产通道未装配" + DeployIssue);
        var bytes = LoadVariantOrThrow(sheetVariantId, "整体提取结果");
        var sheetDims = ReadDims(bytes);
        var components = AlphaComponents.Split(bytes, new AlphaComponents.Options
        {
            AlphaThreshold = alphaThreshold ?? 8,
            MinArea = minArea ?? 4,
            Padding = padding ?? 0,
        });

        var job = snap.Job;
        var taskId = $"uiss_{job.JobId[4..]}";
        var list = new List<SplitComponent>();
        for (var i = 0; i < components.Count; i++)
        {
            var c = components[i];
            var vid = _assets.Save(job.ScreenId, job.JobId, taskId, i, c.Png, "png");
            list.Add(new SplitComponent(c.Index,
                UiSplitBbox.From(c.Bounds.X, c.Bounds.Y, c.Bounds.W, c.Bounds.H), vid.ToString(), c.Area));
        }

        Mutate(job.ScreenId, job.JobId, m =>
        {
            // 切分不改元素清单；组件清单落在作业上（直接采用组件切片前据此校验 agent 已看过）。同一张切图重切即替换旧记录。
            m.Components.RemoveAll(c => c.SheetVariantId == sheetVariantId);
            m.Components.AddRange(list.Select(c => new UiSplitComponentRecord
            {
                SheetVariantId = sheetVariantId,
                Index = c.Index,
                VariantId = c.VariantId,
                Bounds = c.Bounds,
            }));
            return true;
        }, actor, "split", note:$"泛洪切分 {sheetVariantId}({sheetDims.W}x{sheetDims.H}) → {list.Count} 组件");

        PipeLog.Info(Module, $"split {job.JobId}: sheet={sheetVariantId} → {list.Count} 组件");
        return new SplitResult(sheetVariantId, sheetDims.W, sheetDims.H, list);
    }

    // ─────────────────────────── 采用 / 放弃 ───────────────────────────

    public sealed record ApplyResult(UiSplitJob Job, string? LayerId, string? BackgroundVariantId, UiSplitBbox? Rect);

    /// <summary>
    /// 采用某次结果：
    /// - elementId 给了 → 把该元素范围的像素贴回底图（有裁剪矩形时只贴那一块，§4.4），
    ///   抠图落成智能图层写进图层文档，元素标完成；
    /// - elementId 不给 → 视为**底图采用**（线路二生成的纯背景 / 局部编辑整图），底图整体换成该结果。
    /// 与已采用元素的范围重叠不报冲突：采用只搬工作流改过、且当前底图仍等于其输入的像素（三方比较，先采用者保留），已采用的像素不被带回。
    /// </summary>
    public ApplyResult Apply(UiSplitSnapshot snap, string? elementId,
        string? taskId, string? variantId, string actor)
    {
        RequireRunning(snap.Job);
        if (_assets == null) throw new InvalidOperationException("资产通道未装配" + DeployIssue);
        if (string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(variantId))
            throw new InvalidOperationException("taskId 或 variantId 必填");

        var job = snap.Job;
        UiSplitElement? element = null;
        UiSplitAttempt attempt = new() { Op = "adopt" };
        string? cutoutVariantId = null;
        // rect = 本次实际搬动像素的外接框（写进 accepted.rect，供被抹提醒用；组件切片不改底图记 null）；layerBox = 抠图层落点（工作流裁剪框，只影响落层）。
        UiSplitBbox? rect = null;
        UiSplitBbox? layerBox = null;
        UiSplitBbox? removeBoxBbox = null;
        string? newBackgroundVariantId = null;
        var bgLabel = "换底图";

        if (!string.IsNullOrWhiteSpace(elementId))
        {
            element = job.Elements.FirstOrDefault(e => e.Id == elementId)
                ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(job)}");
            attempt = element.Attempts.FirstOrDefault(a =>
                    (!string.IsNullOrWhiteSpace(taskId) && a.TaskId == taskId)
                    || (!string.IsNullOrWhiteSpace(variantId) && a.VariantId == variantId));
            if (attempt == null && !string.IsNullOrWhiteSpace(variantId))
            {
                // 线路二的直接采用：泛洪切出的组件没有"提交尝试"环节，apply 时首次登记（设计内流程，
                // skill ref/01 第五步）。taskId 路径没有这条豁免——taskId 必须对得上已登记的尝试。
                attempt = new UiSplitAttempt
                {
                    Seq = element.Attempts.Count + 1,
                    Op = "component",
                    VariantId = variantId,
                    At = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    Note = "直接采用组件切片",
                };
            }
            if (attempt == null)
                throw new InvalidOperationException(
                    $"元素 {elementId} 没有对得上的尝试记录（taskId={taskId ?? "-"} variantId={variantId ?? "-"}）；先提交再采用");
            // 同一次结果不许再采一次；重抠出来的新结果（另一次尝试）允许替换旧采用。
            if (element.State == UiSplitJob.StateDone && element.Accepted?.Seq == attempt.Seq)
                throw new InvalidOperationException($"元素 {element.Id} 已经采用过（先撤销或选别的结果）");
        }
        else
        {
            // 底图采用（不带 elementId）：必须按 taskId 找到本作业登记过的尝试（bbox 编辑 / 整体提取 / 元素编辑都在里面）。
            if (string.IsNullOrWhiteSpace(taskId))
                throw new InvalidOperationException("整图采用需要 taskId（直接采用组件切片须带 elementId）");
            attempt = FindAttemptByTask(job, taskId, out _)
                ?? throw new InvalidOperationException($"这个任务不是本作业提交的: {taskId}");
            if (attempt.Adopted)
                throw new InvalidOperationException($"任务 {taskId} 的结果已经采用过，同一结果不能再贴回一次");
        }

        if (!string.IsNullOrWhiteSpace(variantId) && element != null && attempt.Op == "adopt")
        {
            // 直接采用一个既有变体（线路二 A 档的组件切片）。
            attempt = new UiSplitAttempt
            {
                Seq = element.Attempts.Count + 1,
                Op = "component",
                VariantId = variantId,
                At = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Note = "直接采用组件切片",
            };
        }

        // 改框失效：这次抠图是按旧框切的，元素的框/形状后来改过——不许采用（人手与 agent 同一判定），必须重抠。
        if (element != null && StaleReason(element, attempt) is { } stale)
            throw new InvalidOperationException($"不能采用：{stale}");

        // 用户在待审里驳回过这次结果：agent 不得绕过用户的审批再采它（要这个元素就重抠出新的一次）。
        if (element != null && attempt.Rejected)
            throw new InvalidOperationException(
                $"元素 {element.Id} 第 {attempt.Seq} 次结果已被驳回（用户在待审里驳回，或已用 ui_split_discard 清掉），不能采用；需要的话用 ui_split_extract 重抠出新的一次");

        // agent 强验证：采用前必须先看过这一次结果（人手路径不受限）。
        if (element != null)
            RequireViewedBeforeAdopt(job, element, attempt, actor);

        var currentBg = CurrentBackground(job);
        var bgBytes = LoadVariantOrThrow(currentBg, "底图");
        var bgDims = ReadDims(bgBytes);
        // 采用前底图快照：首次采纳即此刻当前底图；重扣再采/回采历史在先撤销上次写入后更新为「撤销后的底图」
        // （保证 Accepted.Before 始终保有本元素抠图前的画面，不被上次采纳后的图覆盖、也不丢失后续别的元素/编辑的改动）。
        var beforeVariant = currentBg;

        if (!string.IsNullOrWhiteSpace(variantId) && element != null && attempt.Op is "component" or "sheet" or "text")
        {
            // 组件切片 / 切片重绘的一格 / 文字层：只落层，不改底图，不登记贴回范围（rect=null：不计被抹、不参与邻居判定）。
            // 落点：组件 = 元素自身框；切片重绘 / 文字 = 切回/渲染算出的原图坐标。
            cutoutVariantId = attempt.VariantId;
            layerBox = attempt.Op is "sheet" or "text" && attempt.Rect is { W: > 0, H: > 0 } r
                ? r
                : CutoutPlaceBox(element, null);
        }
        else
        {
            var task = _tasks?.Get(attempt.TaskId)
                ?? throw new InvalidOperationException($"任务不存在: {attempt.TaskId}（任务丢失要如实重提）");
            var rec = task.Record
                ?? throw new InvalidOperationException($"任务 {attempt.TaskId} 还没有记录（可能仍在排队）");
            // 归属校验：任务必须是本作业的 screen、本作业提交的，别的作业/screen 的结果不许贴进来。
            if (!string.Equals(rec.ScreenId, job.ScreenId, StringComparison.Ordinal)
                || !string.Equals(rec.ContentId, job.ScreenId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"任务 {attempt.TaskId} 不是本作业（screen {job.ScreenId}）提交的，拒绝采用");
            if (!string.Equals(rec.Status, "done", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"任务 {attempt.TaskId} 还没完成（当前 {rec.Status}{(string.IsNullOrEmpty(rec.Error) ? "" : ": " + rec.Error)}），不能采用");
            if (rec.ResultVariantIds.Length == 0)
                throw new InvalidOperationException($"任务 {attempt.TaskId} 完成但没有产物（如实报，不猜）");

            switch (rec.Role)
            {
                case RemoveSplitRole when rec.ResultVariantIds.Length >= 2 && element != null:
                {
                    var bgResult = rec.ResultVariantIds[0];
                    cutoutVariantId = rec.ResultVariantIds[1].ToString();
                    // 抠图层落在工作流裁剪出的那块（抠图产物就是那么大）；移除贴回严格与发图逻辑同框（RemovePasteBox）。
                    layerBox = CutoutPlaceBox(element, rec);
                    var removeBox = RemovePasteBox(element, attempt, rec, bgDims.W, bgDims.H);
                    removeBoxBbox = BoxToBbox(removeBox);
                    var inputBytes = LoadVariantOrThrow(InputVariantOf(attempt), "抠图输入底图");
                    var patchBytes = LoadVariantOrThrow(bgResult.ToString(), "结果底图");
                    var cutoutBytes = LoadVariantOrThrow(cutoutVariantId, "抠图产物");
                    var paste = ApplyRemovalToBackground(
                        job, element, bgBytes, inputBytes, patchBytes, cutoutBytes, BoxOf(layerBox!), removeBox, ref beforeVariant);
                    rect = BoxToBbox(RequireChanged(paste.Changed, attempt));
                    newBackgroundVariantId = SaveJobVariant(job, "uisa", paste.Image).ToString();
                    break;
                }
                case EditorInpaintRole when element == null:
                {
                    // 局部编辑只贴它登记的目标框及其 GH_CropRestore 扩展+羽化带，不用工作流回执的裁剪框；没有登记范围就如实报，不整张替换。
                    if (attempt.Rect is not { W: > 0, H: > 0 })
                        throw new InvalidOperationException(
                            $"任务 {attempt.TaskId} 没有登记编辑范围，不能安全采用（如实报，不整张替换）");
                    var editPatchBytes = LoadVariantOrThrow(rec.ResultVariantIds[0].ToString(), "编辑结果底图");
                    // 同一规则：只搬工作流改过的像素（输入 = 提交时的底图，当前底图仍等于它的像素才搬；先采用者保留）。
                    var editInput = LoadVariantOrThrow(InputVariantOf(attempt), "编辑输入底图");
                    // 走 GH_CropRestore 同源遮罩口径（外扩 4% + 羽化 5%）：避免框边权重 1→0 硬切出方形接缝（scr_21802a68 事故）。
                    // 首次移除（输入=当前底图）走 threeWay=true；重移除（输入=移除前底图，≠当前底图）走 threeWay=false 覆盖旧修补。
                    var target = BoxOf(attempt.Rect!);
                    var editRange = PasteShape.Of(target, attempt.Shape == BboxMask.ShapeEllipse, CropRestoreOf(), 0);
                    var editThreeWay = string.Equals(InputVariantOf(attempt), currentBg, StringComparison.Ordinal);
                    var editPasted = BackgroundPatch.PasteChanged(bgBytes, editInput, editPatchBytes,
                        target.Inflate(editRange.Reach), editRange.Weight, threeWay: editThreeWay, forceWindow: !editThreeWay);
                    newBackgroundVariantId = SaveJobVariant(job, "uisa", editPasted.Image).ToString();
                    var editBox = RequireChanged(editPasted.Changed, attempt);
                    rect = BoxToBbox(editBox);
                    bgLabel = (attempt.Note == "移除" ? "去字 " : "局部编辑 ") + $"({editBox.X},{editBox.Y}) {editBox.W}x{editBox.H}";
                    break;
                }
                case RemoveSplitRole:
                    throw new InvalidOperationException(
                        "移除拆图的结果是「元素 + 底图」成对的，必须带 elementId 按 element 采用");
                case EditorInpaintRole:
                    throw new InvalidOperationException(
                        "局部编辑的产物是整图，只能作底图采用（不带 elementId）；元素请走 extract");
                default:
                    throw new InvalidOperationException(
                        $"任务 {attempt.TaskId} 的角色 '{rec.Role ?? "(无)"}' 不能作为拆 UI 产物采用");
            }
        }

        // 重抠 = 元素已采用过（图层按名字对应元素，旧层即同名层）；首次采用不带旧层。
        var wasAdopted = element?.Accepted != null;

        // 落草稿：每个采用动作是草稿操作栈里的一个独立步骤；过程中不保存、不出版本。
        string? layerId = null;
        string? replaceNote = null;
        if (element != null && cutoutVariantId != null)
        {
            // 抠一个元素 = 落元素层 +（若剥了底）换底，同一步。落层调编辑器同一个 ApplyRemoveSplit，目标 = 开工时的底图层。
            var cutoutUrl = GenUrl(cutoutVariantId);
            var repairedUrl = newBackgroundVariantId == null ? null : GenUrl(newBackgroundVariantId);
            var cutDims = ReadDims(LoadVariantOrThrow(cutoutVariantId, "抠图产物"));
            var elemId = element.Id;
            var elementName = element.Name;
            var box = layerBox ?? element.Bbox;
            RecordStep(job, actor, $"抠 {elemId} {elementName}", doc =>
            {
                // 先落新智能图层（新 id，不与旧的撞），再撤下旧的（同一步，撤销即整步回到旧结果）。
                var res = Media.LayerDocOps.ApplyRemoveSplit(doc, job.BaseLayerId, new Media.LayerDocOps.RemoveSplitParams
                {
                    RepairedUrl = repairedUrl,
                    CutoutUrl = cutoutUrl,
                    SrcW = cutDims.W,
                    SrcH = cutDims.H,
                    X = box.X,
                    Y = box.Y,
                    W = box.W > 0 ? box.W : cutDims.W,
                    H = box.H > 0 ? box.H : cutDims.H,
                    SmartName = elementName,
                });
                layerId = res.SmartLayerId;
                // 同名层（除刚落的这层外）= 本元素的旧层。首次采用从不撤任何层。
                // 重抠：0 个（旧层已被用户手删）只落新层；1 个撤下；多个不猜、一个都不撤，只落新层并记 Warn。
                if (!wasAdopted) return res.DocJson;
                var sameName = FindLayersByName(res.DocJson, elementName)
                    .Where(l => LayerIdOf(l) != res.SmartLayerId)
                    .ToList();
                if (sameName.Count == 1)
                {
                    // 替换是编辑不是删除：新层落到旧层原位、视图标记（含锁定）搬过去；不经 RemoveLayer，锁定不挡重抠。
                    replaceNote = "旧层已由新层替换";
                    return Media.LayerDocOps.ReplaceLayer(res.DocJson, LayerIdOf(sameName[0]), res.SmartLayerId);
                }
                if (sameName.Count > 1)
                {
                    replaceNote = $"图层里有 {sameName.Count} 个同名「{elementName}」，未撤任何旧层，请在编辑器里核对";
                    PipeLog.Warn(Module, $"apply {job.JobId}: 元素 {elemId}（{elementName}）重抠时同名层 {sameName.Count} 个，不猜删，只落新层");
                }
                return res.DocJson;
            });
        }
        else if (newBackgroundVariantId != null)
        {
            // 去字 / 局部编辑 / 整体提取：只换底图层的像素（按图层 id，不按名字）。
            var bgUrl = GenUrl(newBackgroundVariantId);
            RecordStep(job, actor, bgLabel, doc => Media.LayerDocOps.ReplaceLayerUrl(doc, job.BaseLayerId, bgUrl));
        }

        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var note = element != null
            ? $"采用 → 元素 {element.Id} 落层 {layerId}{(newBackgroundVariantId != null ? "，底图已贴回" : "")}{(replaceNote != null ? $"（{replaceNote}）" : "")}"
            : $"采用 → 底图换成 {newBackgroundVariantId}";
        var saved = Mutate(job.ScreenId, job.JobId, m =>
        {
            if (element != null)
            {
                var e = m.Elements.First(x => x.Id == element.Id);
                // 记在尝试本身上：之后它若被新的采用替换，面板据此标「被新尝试替换」（而不是「未采用」）。
                if (e.Attempts.FirstOrDefault(a => a.Seq == attempt.Seq) is { } hit)
                    hit.Adopted = true;
                else
                {
                    attempt.Adopted = true;
                    e.Attempts.Add(attempt);
                }
                e.State = UiSplitJob.StateDone;
                e.Accepted = new UiSplitAccept
                {
                    Seq = attempt.Seq,
                    Rect = rect,
                    At = now,
                    BeforeBackgroundVariantId = beforeVariant,
                    AfterBackgroundVariantId = newBackgroundVariantId,
                    CutoutVariantId = cutoutVariantId,
                    LayerBox = layerBox is { W: > 0, H: > 0 } lb ? UiSplitBbox.From(lb.X, lb.Y, lb.W, lb.H) : null,
                    RemoveBox = removeBoxBbox,
                };
            }
            else if (FindAttemptByTask(m, taskId!, out _) is { } adopted)
            {
                adopted.Adopted = true;
            }
            return true;
        }, actor, "apply", elementId, note);

        PipeLog.Info(Module, $"apply {job.JobId}: element={elementId ?? "(背景)"} task={taskId ?? "-"} variant={variantId ?? "-"} layer={layerId ?? "-"} bg={newBackgroundVariantId ?? "未换"}");
        // 回报当前生效底图（未剥过 = 原图），作业里仍存 ""（空 = 底图即原图）。
        return new ApplyResult(saved.Job, layerId, newBackgroundVariantId ?? CurrentBackground(job), rect);
    }

    /// <summary>
    /// 用户在「待审」里按尝试号审批：采用 = 走与 agent 同一个 <see cref="Apply"/>（人手 actor 不受「先看图」限制，其余规则一字不差）。
    /// 组件切片没有任务号，按它的 variantId 采用；其余按 taskId。
    /// 可采状态 = 待判断（首次采纳）或被新尝试替换（回采历史，2026-11-30 用户定稿：采了新版想换回旧版，换图层 + 底图贴回同一条规则）；
    /// 别的态（在抠/已采用=当前就是它/已失效/驳回过）一律拒。
    /// </summary>
    public ApplyResult ApproveAttempt(UiSplitSnapshot snap, string elementId, int seq, string actor)
    {
        var (element, attempt) = FindReviewableAttempt(snap.Job, elementId, seq, allowReplaced: true);
        return string.IsNullOrWhiteSpace(attempt.TaskId)
            ? Apply(snap, element.Id, null, attempt.VariantId, actor)
            : Apply(snap, element.Id, attempt.TaskId, null, actor);
    }

    /// <summary>
    /// 用户在「待审」里驳回这次结果：只给这次尝试打 Rejected（派生态变「未采用」，退出待审），元素仍是待做，
    /// 等 agent 重抠；不放弃元素（放弃是另一个决定，需要写原因）。
    /// </summary>
    public UiSplitSnapshot RejectAttempt(UiSplitSnapshot snap, string elementId, int seq, string actor)
    {
        RequireRunning(snap.Job);
        var (element, attempt) = FindReviewableAttempt(snap.Job, elementId, seq, allowReplaced: false);
        var result = Mutate(snap.Job.ScreenId, snap.Job.JobId, job =>
        {
            var e = job.Elements.First(x => x.Id == element.Id);
            var a = e.Attempts.First(x => x.Seq == attempt.Seq);
            if (a.Rejected) return false;
            a.Rejected = true;
            return true;
        }, actor, "reject", element.Id,
            element.State == UiSplitJob.StateDone
                ? $"驳回第 {attempt.Seq} 次抠图结果（元素已采用，当前采用的结果不动）"
                : $"驳回第 {attempt.Seq} 次抠图结果（元素回到待做，等重抠）");
        PipeLog.Info(Module, $"reject {snap.Job.JobId}: {element.Id} seq={attempt.Seq} by {actor}");
        return result;
    }

    /// <summary>
    /// 清掉一个元素「多余的待判断候选」（agent 的 ui_split_discard）：与用户在待审里点「驳回」同一条规则同一个入口（<see cref="RejectAttempt"/>），
    /// 只给这次尝试打 Rejected，**元素状态与当前采用的结果完全不动**——所以已采用（done）的元素照样能清（放弃元素不行：那会作废已采用的结果）。
    /// 给 taskId 按任务号找尝试；不给 = 元素最近一次尝试（待判断只可能是它）。
    /// </summary>
    public UiSplitSnapshot DiscardCandidate(UiSplitSnapshot snap, string elementId, string? taskId, string actor)
    {
        var element = snap.Job.Elements.FirstOrDefault(e => e.Id == elementId)
            ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(snap.Job)}");
        UiSplitAttempt? attempt;
        if (!string.IsNullOrWhiteSpace(taskId))
            attempt = element.Attempts.FirstOrDefault(a => a.TaskId == taskId)
                ?? throw new InvalidOperationException($"元素 {elementId} 没有任务号为 {taskId} 的尝试");
        else
            attempt = element.LastAttempt
                ?? throw new InvalidOperationException($"元素 {elementId} 还没有任何尝试，没有可清的候选");
        return RejectAttempt(snap, elementId, attempt.Seq, actor);
    }

    /// <summary>
    /// 已采用（done）却仍挂着「待判断」候选的元素：采用了某一版、又有另一版（通常是更晚提交的）出了结果没人处理。
    /// 它们不算「待判断」（那是未做元素的口径），但会一直占着待审——status 点名，提醒 agent 用 ui_split_discard 清掉或 apply 换上。
    /// </summary>
    public IReadOnlyList<string> LeftoverCandidateIds(UiSplitJob job)
        => job.Elements
            .Where(e => e.State == UiSplitJob.StateDone && e.LastAttempt is { } a && AttemptStateOf(e, a) == "待判断")
            .Select(e => e.Id)
            .ToList();

    /// <summary>找元素的可审批尝试：allowReplaced=true（采用/回采）认「待判断」与「被新尝试替换」；false（驳回）只认「待判断」。态不符如实报。</summary>
    (UiSplitElement Element, UiSplitAttempt Attempt) FindReviewableAttempt(UiSplitJob job, string elementId, int seq, bool allowReplaced)
    {
        var element = job.Elements.FirstOrDefault(e => e.Id == elementId)
            ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(job)}");
        var attempt = element.Attempts.FirstOrDefault(a => a.Seq == seq)
            ?? throw new InvalidOperationException($"元素 {elementId} 没有第 {seq} 次尝试");
        var state = AttemptStateOf(element, attempt);
        var ok = state == "待判断" || (allowReplaced && state == "被新尝试替换");
        if (!ok)
            throw new InvalidOperationException(
                allowReplaced
                    ? $"元素 {elementId} 第 {seq} 次结果当前是「{state}」，不能采纳（只有待判断与被新尝试替换的结果可采）"
                    : $"元素 {elementId} 第 {seq} 次结果当前是「{state}」，不在待审（可能已被处理，刷新看看）");
        return (element, attempt);
    }

    public UiSplitSnapshot Abandon(UiSplitSnapshot snap, string elementId, string reason, string actor)
    {
        RequireRunning(snap.Job);
        if (string.IsNullOrWhiteSpace(reason))
            throw new InvalidOperationException("放弃必须写明原因（事后要能看懂为什么放弃）");
        var result = Mutate(snap.Job.ScreenId, snap.Job.JobId, job =>
        {
            var e = job.Elements.FirstOrDefault(x => x.Id == elementId)
                ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(job)}");
            if (e.State == UiSplitJob.StateDone)
                throw new InvalidOperationException(
                    $"元素 {elementId} 已采用（完成），不能放弃——放弃会作废已采用的结果。" +
                    "要清掉它多余的待审候选用 ui_split_discard；采用错了想重来，直接对它 ui_split_extract 重抠再 ui_split_apply");
            e.State = UiSplitJob.StateAbandoned;
            e.AbandonReason = reason;
            return true;
        }, actor, "abandon", elementId, Trunc(reason, 120));
        PipeLog.Info(Module, $"abandon {snap.Job.JobId}: {elementId} ← {Trunc(reason, 80)}");
        return result;
    }

    /// <summary>
    /// 收工：全部元素走完（完成或放弃）才能收，返回前 agent 应已看过 recompose。汇总由 status 现算。
    /// 收工 = 流水线结束 = 把版本草稿保存为新版本一次（草稿无改动则不出版本）。
    /// </summary>
    public UiSplitSnapshot Finish(UiSplitSnapshot snap, string actor)
    {
        RequireRunning(snap.Job);
        var todo = snap.Job.Elements.Where(e => e.State == UiSplitJob.StateTodo).ToList();
        if (todo.Count > 0)
            throw new InvalidOperationException(
                "还有未走完的元素，先处理或放弃再收工：" +
                string.Join("、", todo.Select(e => $"{e.Id}（{e.Name}）")));
        // 已采用的元素若改过框，它的落层是按旧框切的：不许带着旧结果收工，必须重抠。
        var staleDone = snap.Job.Elements.Select(StaleAcceptedReason).Where(r => r != null).ToList();
        if (staleDone.Count > 0)
            throw new InvalidOperationException(
                "有元素改过框、已采用的结果是按旧框切的，先重抠（ui_split_extract，已采用的可重抠）再收工：\n" +
                string.Join("\n", staleDone));
        var committed = CommitDraft(snap.Job);
        var result = Mutate(snap.Job.ScreenId, snap.Job.JobId, job =>
        {
            job.Status = UiSplitJob.StatusDone;
            ClearWorkingBaseBackup(job);
            if (committed != null) job.CommittedVariantId = committed;
            return true;
        }, actor, "finish", note: $"收工：完成 {snap.Job.Elements.Count(e => e.State == UiSplitJob.StateDone)}，放弃 {snap.Job.Elements.Count(e => e.State == UiSplitJob.StateAbandoned)}" +
                                  (committed != null ? $"，保存为新版本 {committed}" : "，草稿无改动、未出新版本"));
        PipeLog.Info(Module, $"finish {snap.Job.JobId} committed={committed ?? "-"}");
        return result;
    }

    /// <summary>
    /// 停止（人的动作，经 HTTP 路由）：同收工一样把草稿保存为新版本一次，作业标 stopped。
    /// 保存失败（如合成结果与已有版本重复）则整体报错、作业保持进行中，草稿保留可继续改。
    /// </summary>
    public UiSplitSnapshot Stop(UiSplitSnapshot snap, string actor)
    {
        if (snap.Job.Status != UiSplitJob.StatusRunning)
            return snap;
        var committed = CommitDraft(snap.Job);
        var result = Mutate(snap.Job.ScreenId, snap.Job.JobId, job =>
        {
            if (job.Status != UiSplitJob.StatusRunning) return false;
            job.Status = UiSplitJob.StatusStopped;
            if (committed != null) job.CommittedVariantId = committed;
            return true;
        }, actor, "stop", note: "用户停止作业" + (committed != null ? $"，保存为新版本 {committed}" : "，草稿无改动、未出新版本"));
        PipeLog.Info(Module, $"stop {snap.Job.JobId} committed={committed ?? "-"}");
        return result;
    }

    // ─────────────────────────── 针对性处理 ───────────────────────────

    public sealed record EditSubmission(string TaskId, string ModelId, UiSplitBbox Bbox);

    /// <summary>
    /// 针对性处理（编辑器「AI 局部编辑」的任务角色）：作用于底图某个区域或某个元素范围。
    /// prompt 空 = 移除（去字、去残留）；非空 = 局部修改。产物是整张新底图，经 ui_split_apply 换上。
    /// </summary>
    public EditSubmission Edit(UiSplitSnapshot snap, string? elementId,
        UiSplitBbox? bbox, string? prompt, int? steps, int? seed, string actor, string? shape = null)
    {
        RequireRunning(snap.Job);
        if (_tasks == null || _providerConfig == null || _assets == null)
            throw new InvalidOperationException("任务通道未装配，无法提交局部编辑任务" + DeployIssue);
        if (elementId == null && bbox == null)
            throw new InvalidOperationException("elementId 或 bbox 二选一（局部编辑要有范围）");
        if (elementId != null && bbox != null)
            throw new InvalidOperationException("elementId 与 bbox 只给一个（按元素就别再框范围）");

        var (provider, model, roleErr) = _providerConfig.ResolveForTask(EditorInpaintRole);
        if (provider == null || model == null)
            throw new InvalidOperationException(roleErr ?? $"任务角色 '{EditorInpaintRole}' 未解析出模型");

        var job = snap.Job;
        var bgVariant = CurrentBackground(job);
        var bgBytes = LoadVariantOrThrow(bgVariant, "底图");
        var dims = ReadDims(bgBytes);
        var rect = elementId != null
            ? job.Elements.FirstOrDefault(e => e.Id == elementId)?.Bbox
                ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(job)}")
            : bbox!;
        if (prompt is { Length: 0 } ) prompt = null;
        if (prompt == null && !model.Capabilities.PromptOptional)
            throw new InvalidOperationException("prompt 必填：当前模型不支持空提示词（空=移除）");
        // 遮罩形状：按元素给的就用元素的；按 bbox 框的看 shape 参数（缺省 rect）。
        if (shape != null && !BboxMask.IsShape(shape))
            throw new InvalidOperationException("shape 只能是 rect（方框，缺省）| ellipse（圆形：框内切椭圆）");
        var editShape = elementId != null
            ? job.Elements.First(x => x.Id == elementId).Shape
            : shape ?? BboxMask.ShapeRect;

        // 与在途任务的框不重叠（同 Extract，只看框本身）：编辑结果只贴自己的范围，重叠就会互相覆盖。
        var mine = new BboxMask.Box(rect.X, rect.Y, rect.W, rect.H);
        foreach (var hit in InFlightRanges(job, dims.W, dims.H))
        {
            if (!FramesOverlap(mine, hit.Range)) continue;
            throw new InvalidOperationException(
                $"编辑范围与在途任务 {hit.TaskId}（{hit.Label}）的框重叠，会互相覆盖；等它完成或失败后再提交");
        }

        // 重移除：若该元素（或同区域作业级修补）之前已移除并采纳过，当前底图上是上次修坏的残影，
        // 必须回到「移除前的底图」作为输入（与重抠 SmartRebuildInput 同口径），绝不能拿已经擦坏的图二次擦除。
        if (elementId != null)
        {
            var el = job.Elements.First(x => x.Id == elementId);
            var prevSource =
                el.Attempts.FirstOrDefault(a => a.Op == "edit" && a.Adopted && !string.IsNullOrEmpty(a.SourceVariantId))?.SourceVariantId
                ?? job.JobAttempts.FirstOrDefault(a => a.Adopted && a.Rect != null
                    && FramesOverlap(BoxOf(a.Rect), mine) && !string.IsNullOrEmpty(a.SourceVariantId))?.SourceVariantId
                ?? (el.State == UiSplitJob.StateDone ? job.SourceVariantId : null);
            if (!string.IsNullOrEmpty(prevSource) && !string.Equals(prevSource, bgVariant, StringComparison.Ordinal))
            {
                bgVariant = prevSource;
                bgBytes = LoadVariantOrThrow(bgVariant, "移除前底图");
            }
        }

        var request = BuildEditorInpaintRequest(job, mine, 0, editShape, elementId, bgBytes, prompt, model, steps, seed);
        var taskId = _tasks.SubmitImageTaskWithRole(
            provider, model, EditorInpaintRole, request,
            job.ScreenId, job.ScreenId,
            new[] { bgVariant },
            secret: SplitSecretFor(provider, job));

        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var note = $"edit {elementId ?? "区域(" + rect.X + "," + rect.Y + "," + rect.W + "x" + rect.H + ")"} → {taskId}（{(prompt == null ? "移除" : Trunc(prompt, 60))}）";
        // 登记尝试：按元素编辑挂在元素上；按 bbox 编辑挂在作业级列表（同样要能查进度、能采用）。
        Mutate(job.ScreenId, job.JobId, m =>
        {
            if (elementId != null)
            {
                var e = m.Elements.First(x => x.Id == elementId);
                e.Attempts.Add(new UiSplitAttempt
                {
                    Seq = e.Attempts.Count + 1,
                    Op = "edit",
                    TaskId = taskId,
                    SourceVariantId = bgVariant,
                    Rect = rect,
                    Shape = editShape,
                    At = now,
                    Note = prompt == null ? "移除" : Trunc(prompt, 80),
                });
            }
            else
            {
                m.JobAttempts.Add(new UiSplitAttempt
                {
                    Seq = m.JobAttempts.Count + 1,
                    Op = "edit",
                    TaskId = taskId,
                    SourceVariantId = bgVariant,
                    Rect = rect,
                    Shape = editShape,
                    At = now,
                    Note = prompt == null ? "移除" : Trunc(prompt, 80),
                });
            }
            return true;
        }, actor, "edit", elementId, note);

        PipeLog.Info(Module, $"edit {job.JobId}: {note}");
        return new EditSubmission(taskId, model.Id, rect);
    }

    // ─────────────────────────── 文字图层 ───────────────────────────

    public sealed record TextResult(string LayerId, string VariantId, int Width, int Height, UiSplitJob Job, TextRender.TextFit Fit);

    /// <summary>
    /// 建或改文字图层：属性 → **后端渲染**位图（唯一渲染处）→ 按文字框放置 → 落 kind="text" 的层。
    /// 文字框：x/y/w/h 显式给了用显式的；没给的分量取关联元素的 bbox（没有元素则报错，§20：不静默落画布左上）。
    /// 字号必填（不自动定字号）。前端合成把它当位图层画，所以文字只有一处渲染；agent 对比与人看到的是同一张。
    /// </summary>
    public TextResult UpsertText(UiSplitSnapshot snap, string content,
        string? font, double? fontSize,
        TextRender.PaintSpec? fill, TextRender.StrokeSpec? stroke,
        TextRender.GlowSpec? glow, TextRender.ShadowSpec? shadow,
        bool bold, bool italic,
        double? letterSpacing, double? lineHeight, string? hAlign, string? vAlign, double? opacity,
        string? layerId, string? elementId,
        int? x, int? y, int? boxW, int? boxH, int? z, string? name,
        string actor)
    {
        RequireRunning(snap.Job);
        if (_assets == null) throw new InvalidOperationException("资产通道未装配" + DeployIssue);
        var job = snap.Job;
        if (fontSize is null)
            throw new InvalidOperationException("字号必填：手动给定像素字号（大写字母/汉字高度为参照），不自动定字号");

        var request = new TextRender.Request
        {
            Content = content,
            Font = font,
            FontSize = fontSize.Value,
            Fill = fill ?? new TextRender.PaintSpec { Type = "solid", Color = "#FFFFFF" },
            Stroke = stroke,
            Glow = glow,
            Shadow = shadow,
            Bold = bold,
            Italic = italic,
            LetterSpacing = letterSpacing ?? 0,
            LineHeight = lineHeight ?? 1.3,
            HAlign = hAlign ?? "left",
            VAlign = vAlign ?? "top",
            Opacity = opacity ?? 1,
        };
        Func<string, byte[]?>? loadUserFont = font == null
            ? null
            : name => ReadUserFont(_fontRoot, name);
        var rendered = TextRender.Render(request, loadUserFont);
        var variant = _assets.Save(job.ScreenId, job.JobId,
            $"uist_{Guid.NewGuid().ToString("N")[..8]}", 0, rendered.Png, "png");

        // 文字框：显式分量优先，缺省分量取元素 bbox（文字元素的框）。
        // 既没关联元素、也没给框位置 → 拒绝（§20：曾静默落到画布左上 (0,0)，文字「按画布对齐」挤成一堆，实测第三轮）。
        var element = elementId == null ? null : job.Elements.FirstOrDefault(e => e.Id == elementId)
            ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(job)}");
        if (element is { State: UiSplitJob.StateAbandoned })
            throw new InvalidOperationException($"元素 {element.Id}（{element.Name}）已放弃，不能再落文字（要做先改回待做）");
        // 拆 UI 的文字层都对应清单里的一个文字元素：文本框缺省 = 该元素 bbox（用户：「文本框不是应该是和bbox框默认位置吗」）。
        // 改已有文字层（layerId）时可沿用该层登记的元素；新建必须带 elementId。
        if (element == null && layerId == null)
            throw new InvalidOperationException(
                "elementId 必填：带上这个文字层对应的清单文字元素 id，文本框缺省就是它的 bbox，文字在框内按 hAlign/vAlign 对齐（不会按画布对齐）。" +
                "清单里还没有这个文字元素就先用 ui_split_plan 加上。");
        var frameX = x ?? element?.Bbox.X;
        var frameY = y ?? element?.Bbox.Y;
        if (frameX is null || frameY is null)
            throw new InvalidOperationException(
                "文字图层要有文字框：带 elementId（用该文字元素的框），或显式给框位置 x、y（最好连同宽 w、高 h）。" +
                "文字按这个框做水平/垂直对齐，不会按画布对齐。");
        var frame = new TextRender.TextFrame(
            frameX.Value,
            frameY.Value,
            boxW ?? element?.Bbox.W,
            boxH ?? element?.Bbox.H);
        var placement = TextRender.Place(rendered, frame, request.HAlign, request.VAlign);
        var w = rendered.Width;
        var h = rendered.Height;
        var px = placement.LayerX;
        var py = placement.LayerY;
        var zVal = z ?? (element?.Z ?? (job.Elements.Count == 0 ? 0 : job.Elements.Max(e2 => e2.Z) + 1));

        var textUrl = GenUrl(variant.ToString());
        var textName = name ?? element?.Name ?? "文字";
        var textProps = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new
        {
            content,
            font = request.Font,
            fontSize = request.FontSize,
            fill = request.Fill,
            stroke = request.Stroke,
            glow = request.Glow,
            shadow = request.Shadow,
            bold = request.Bold,
            italic = request.Italic,
            letterSpacing = request.LetterSpacing,
            lineHeight = request.LineHeight,
            hAlign = request.HAlign,
            vAlign = request.VAlign,
            opacity = request.Opacity,
            // 文字框（画布像素）：w/h 为 null = 按墨迹尺寸。层位置由它与对齐放置得出。
            box = new { x = frame.X, y = frame.Y, w = frame.W, h = frame.H },
            // 超框报告与外扩量（渲染派生，每次渲染回写）：margin 供编辑器识别效果外扩。
            fit = placement.Fit,
            margin = rendered.Margin,
        }, UiSplitJson.Opts));
        var textLayerId = "";
        RecordStep(job, actor, element != null ? $"文字 {element.Id}" : "文字", doc =>
        {
            // 元素的文字层 = 文档里同名（元素名）的那一层，只按元素名查（不看 name 参数）。
            // 恰好 1 个且是文字层 = 原地更新；其余（0 个、多个、同名层不是文字层）= 新建一层，多个时记 Warn 不猜。
            var updateLayerId = layerId;
            if (element != null && updateLayerId == null)
            {
                var sameName = FindLayersByName(doc, element.Name);
                if (sameName.Count > 1)
                    PipeLog.Warn(Module, $"text {job.JobId}: 元素 {element.Id}（{element.Name}）同名层 {sameName.Count} 个，不猜哪个是文字层，新建一层");
                else if (sameName.Count == 1
                         && sameName[0].TryGetProperty("kind", out var kind) && kind.GetString() == "text")
                    updateLayerId = LayerIdOf(sameName[0]);
            }

            var inserted = Media.LayerDocOps.UpsertTextLayer(doc, new Media.LayerDocOps.TextLayerParams
            {
                LayerId = updateLayerId,
                ElementId = elementId,
                Name = textName,
                Url = textUrl,
                SrcW = w,
                SrcH = h,
                X = px,
                Y = py,
                W = w,
                H = h,
                Z = zVal,
                Text = textProps,
            });
            textLayerId = inserted.LayerId;
            return inserted.DocJson;
        });

        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var saved = Mutate(job.ScreenId, job.JobId, m =>
        {
            if (elementId != null)
            {
                var e = m.Elements.First(xx => xx.Id == elementId);
                var textAttempt = new UiSplitAttempt
                {
                    Seq = e.Attempts.Count + 1,
                    Op = "text",
                    VariantId = variant.ToString(),
                    Rect = UiSplitBbox.From(px, py, w, h),
                    At = now,
                    Note = $"文字「{Trunc(content, 40)}」",
                };
                e.Attempts.Add(textAttempt);
                // 文字元素的完成判据：文字层落定即标完成。文字层不改底图，不参与贴回范围冲突判定（Rect 留空）。
                e.State = UiSplitJob.StateDone;
                e.Accepted = new UiSplitAccept { Seq = textAttempt.Seq, Rect = null };
            }
            return true;
        }, actor, "text", elementId, $"文字图层 {textLayerId}「{Trunc(content, 40)}」{w}x{h}");

        PipeLog.Info(Module, $"text {job.JobId}: layer={textLayerId} {w}x{h} font={font ?? "(默认)"}");
        return new TextResult(textLayerId, variant.ToString(), w, h, saved.Job, placement.Fit);
    }

    /// <summary>
    /// 用户字体名白名单（字体名前缀匹配的**安全边界**）：只允许字母/数字/下划线/中划线/点/空格，
    /// 且不得是 <c>.</c>/<c>..</c>、不得含路径分隔符、不得含通配符。中文名照常允许（IsLetter 覆盖 CJK）。
    ///
    /// 为什么必须有这道闸：<see cref="ReadUserFont"/> 按前缀在 assets/fonts 下枚举对比，
    /// 但精确名分支会用 <c>Path.Combine(dir, fontName + ext)</c> —— 名字里带 <c>../</c> 就能把
    /// 探测面推到 fonts 目录之外（虽然只判存在、不回字节，仍是可用的文件探测通道）。
    /// 字体名来自用户/agent 输入，不可信；白名单在**唯一读取入口**处拒，调用方无需各自校验。
    /// </summary>
    internal static bool IsSafeFontName(string? fontName)
    {
        if (string.IsNullOrWhiteSpace(fontName)) return false;
        var name = fontName.Trim();
        if (name is "." or "..") return false;
        foreach (var ch in name)
        {
            // 路径分隔符（含 Windows 反斜杠）与通配符一律拒；其余非法控制字符也拒。
            if (ch is '/' or '\\' or '*' or '?' or ':' or '"' or '<' or '>' or '|') return false;
            if (char.IsControl(ch)) return false;
            // 允许：字母（含中文等）、数字、下划线、中划线、点、空格。
            if (!(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or ' ')) return false;
        }
        return true;
    }

    /// <summary>读用户上传的字体字节（&lt;root&gt;/assets/fonts/&lt;名&gt;.*）。根未知或文件不存在返回 null。
    /// internal 公开给编辑器文字路由复用——文字渲染只有 TextRender 一处，字体读取也不另写第二份。
    /// **字体名必须先过 <see cref="IsSafeFontName"/>**：带 <c>../</c> 的名字在这里返回 null（不探测目录外）。</summary>
    internal static byte[]? ReadUserFont(string? fontRoot, string fontName)
    {
        if (string.IsNullOrWhiteSpace(fontRoot)) return null;
        // 白名单闸（§22：探测面不能靠下游判断兜）：非法名字 = 当作用户字体不存在，交回系统字体。
        if (!IsSafeFontName(fontName)) return null;
        try
        {
            var dir = System.IO.Path.Combine(fontRoot, "assets", "fonts");
            if (!System.IO.Directory.Exists(dir)) return null;
            // 拼出来的路径必须仍在 fonts 目录内（双保险：白名单已挡分隔符，这里再判一次规范化结果）。
            var fullDir = System.IO.Path.GetFullPath(dir);
            foreach (var ext in new[] { ".ttf", ".otf", ".ttc", ".woff2" })
            {
                var path = System.IO.Path.Combine(dir, fontName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? fontName : fontName + ext);
                if (!System.IO.Path.GetFullPath(path).StartsWith(fullDir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (System.IO.File.Exists(path)) return System.IO.File.ReadAllBytes(path);
            }
            // 精确名没有就按前缀找（用户可能传"思源黑体"而文件是"思源黑体-Regular.ttf"）。
            var hit = System.IO.Directory.EnumerateFiles(dir)
                .FirstOrDefault(f => System.IO.Path.GetFileNameWithoutExtension(f)
                    .StartsWith(fontName, StringComparison.OrdinalIgnoreCase));
            return hit == null ? null : System.IO.File.ReadAllBytes(hit);
        }
        catch (System.IO.IOException)
        {
            return null;
        }
    }

    // ─────────────────────────── 看图 ───────────────────────────

    public sealed record ViewResult(byte[] Png, int Width, int Height, IReadOnlyList<UiSplitViews.PanelInfo> Panels, int RemainingPages);

    /// <summary>一次看图调用的全部图（单图模式就一张；crops/components 每次最多 2 张网格）。</summary>
    public sealed record ViewBatch(IReadOnlyList<ViewResult> Images, int RemainingPages, string? Warning = null);

    /// <summary>
    /// 看图各模式（§4.3）。**给模型看的图一律由后端出**；透明相关先画棋盘格/灰度再送（聊天通道转 JPEG 会丢 alpha）。
    /// 遇到合成器不支持的图层种类（曲线层、启用中的蒙版）如实抛错说明，不当没看见。
    /// </summary>
    /// <summary>看图。actor 为 agent 时，compare / components 的展示会记下「看过」（采用前强验证据此放行）。</summary>
    public ViewBatch View(UiSplitSnapshot snap, string mode, JsonElement args, string actor = "")
    {
        if (mode is "crops" or "components")
            return ViewSheets(snap, mode, args, actor);
        var single = ViewSingle(snap, mode, args, actor);
        string? warning = null;
        if (mode == "compare" && Str(args, "elementId") is { } cid && snap.Job.Elements.FirstOrDefault(x => x.Id == cid) is { } cx)
        {
            warning = ErasureNote(cx, ErasedBy(snap.Job, cx));
            // 主动报事实：抠图产物一个全透明像素都没有 = 背景没去掉（多半是提示词漏了「移除背景…输出透明背景PNG」）。只报数，不替 agent 判好坏。
            if ((Str(args, "variantId") ?? LatestCutoutVariant(snap.Job, cx)) is { } cv
                && OpaqueCutoutNote(cx, cv) is { } opaque)
                warning = warning is null ? opaque : warning + "\n" + opaque;
            // 看的这次抠图若是按旧框切的（元素后来改过框），明说：这张图不能当现在这个框的结果。
            if ((Str(args, "variantId") ?? LatestCutoutVariant(snap.Job, cx)) is { } sv
                && AttemptSeqProducing(cx, sv) is { } seq
                && cx.Attempts.FirstOrDefault(a => a.Seq == seq) is { } viewed
                && StaleReason(cx, viewed) is { } staleNote)
                warning = (warning is null ? "" : warning + "\n") + "【已失效】" + staleNote + "；这张图仅供回看，不能采用。";
        }
        return new ViewBatch(new[] { single }, 0, warning);
    }

    /// <summary>
    /// 抠图产物没有任何全透明像素（alpha=0）时的提醒文案；有透明像素返回 null。
    /// 用户原话：「工具检测到没透明通道的时候也可以主动说这个问题」（实测：漏写「移除背景…输出透明背景PNG」的 3 张 alpha=0 像素为 0）。
    /// </summary>
    string? OpaqueCutoutNote(UiSplitElement e, string cutoutVariant)
    {
        byte[] bytes;
        try { bytes = LoadVariantOrThrow(cutoutVariant, "抠图产物"); }
        catch (InvalidOperationException) { return null; } // 取不到图由 compare 本身如实报错，这里不重复
        using var bmp = SKBitmap.Decode(bytes);
        if (bmp == null) return null;
        var transparent = 0;
        for (var y = 0; y < bmp.Height && transparent == 0; y++)
            for (var x = 0; x < bmp.Width; x++)
                if (bmp.GetPixel(x, y).Alpha == 0) { transparent++; break; }
        if (transparent > 0) return null;
        return $"注意：{e.Id}（{e.Name}）这次抠图结果没有任何透明像素——背景没被去掉（整块不透明），不能采用。" +
               "多半是抠图提示词漏了「移除背景和所有外部遮挡物」或「输出透明背景PNG」：按标准句式补全后重抠。";
    }

    /// <summary>网格类（crops/components）：每次最多 2 张 4×4 网格，page 续取。</summary>
    ViewBatch ViewSheets(UiSplitSnapshot snap, string mode, JsonElement args, string actor)
    {
        var job = snap.Job;
        var sourceBytes = LoadVariantOrThrow(job.SourceVariantId, "原图");
        var page = (int)(Num(args, "page") ?? 0);
        if (mode == "crops")
        {
            if (job.Elements.Count == 0)
                throw new InvalidOperationException("清单是空的，先 plan 写元素");
            var specs = job.Elements
                .Select(e => new UiSplitViews.CropSpec($"{e.Id} {e.Name}",
                    new BboxMask.Box(e.Bbox.X, e.Bbox.Y, e.Bbox.W, e.Bbox.H)))
                .ToList();
            var r = UiSplitViews.Crops(sourceBytes, specs, _viewMaxEdge, page);
            return ToBatch(r);
        }
        var sheetVariant = Str(args, "variantId")
            ?? throw new InvalidOperationException("mode=components 需要 variantId（整体提取结果的变体）");
        var sheet = LoadVariantOrThrow(sheetVariant, "整体提取结果");
        var comps = AlphaComponents.Split(sheet);
        var compSpecs = comps.Select(c => new UiSplitViews.CropSpec(
            $"c{c.Index}", new BboxMask.Box(c.Bounds.X, c.Bounds.Y, c.Bounds.W, c.Bounds.H))).ToList();
        if (compSpecs.Count == 0)
            throw new InvalidOperationException("这张图上没有切出任何组件（全透明或全是噪点）");
        var batch = UiSplitViews.Crops(sheet, compSpecs, _viewMaxEdge, page);
        // 本页真正画出来的组件（面板标签 c{Index}）才算看过。
        var shownLabels = batch.Sheets.SelectMany(s => s.Panels).Select(p => p.Label).ToHashSet(StringComparer.Ordinal);
        var shown = comps.Where(c => shownLabels.Contains($"c{c.Index}"))
            .Select(c => new BboxMask.Box(c.Bounds.X, c.Bounds.Y, c.Bounds.W, c.Bounds.H)).ToList();
        MarkComponentsViewed(snap, sheetVariant, shown, actor);
        return ToBatch(batch);
    }

    static ViewBatch ToBatch(UiSplitViews.SheetBatch r)
        => new(r.Sheets.Select(s => new ViewResult(s.Png, s.Width, s.Height, s.Panels, 0)).ToList(), r.RemainingPages);

    /// <summary>单图模式（source/boxes/compare/recompose/text）。</summary>
    ViewResult ViewSingle(UiSplitSnapshot snap, string mode, JsonElement args, string actor)
    {
        var job = snap.Job;
        var sourceBytes = LoadVariantOrThrow(job.SourceVariantId, "原图");
        switch (mode)
        {
            case "source":
            {
                var r = UiSplitViews.Source(sourceBytes, ReadRegionArg(args), _viewMaxEdge);
                return new ViewResult(r.Png, r.Width, r.Height, r.Panels, r.RemainingPages);
            }
            case "background":
            {
                // 当前草稿底图（已采用的贴回都在里面），不是开工原图。区域放大规则同 source。
                var currentBytes = LoadVariantOrThrow(CurrentBackground(job), "当前底图");
                var r = UiSplitViews.Source(currentBytes, ReadRegionArg(args), _viewMaxEdge, "当前底图");
                return new ViewResult(r.Png, r.Width, r.Height, r.Panels, r.RemainingPages);
            }
            case "boxes":
            {
                var specs = job.Elements.Select(e => new UiSplitViews.BoxSpec(
                    e.Id, e.Name, new BboxMask.Box(e.Bbox.X, e.Bbox.Y, e.Bbox.W, e.Bbox.H),
                    ElementLiveState(job, e), e.Shape)).ToList();
                var r = UiSplitViews.Boxes(sourceBytes, specs, _viewMaxEdge, ReadRegionArg(args));
                return new ViewResult(r.Png, r.Width, r.Height, r.Panels, 0);
            }
            case "compare":
            {
                var elementId = Str(args, "elementId")
                    ?? throw new InvalidOperationException("mode=compare 需要 elementId");
                var e = job.Elements.FirstOrDefault(x => x.Id == elementId)
                    ?? throw new InvalidOperationException($"元素不存在: {elementId}。{ElementsHint(job)}");
                var cutoutVariant = Str(args, "variantId") ?? LatestCutoutVariant(job, e)
                    ?? throw new InvalidOperationException(
                        $"元素 {e.Id} 还没有可对比的抠图产物（先 extract 并等任务完成，或给 variantId）");
                var cutout = LoadVariantOrThrow(cutoutVariant, "抠图产物");
                MarkCompareViewed(snap, e, cutoutVariant, actor);
                // 第四格 = 这张抠图所属那次移除尝试的移除结果（不是当前草稿底图：尝试未采用前底图根本没变）。
                var (removalVariant, removalTaskId) = RemovalResultOf(e, cutoutVariant);
                var removal = LoadVariantOrThrow(removalVariant, "移除结果底图");
                // 第一格 = 同一次尝试送进工作流的输入底图（模型当时看到的样子，上层已拿走后的底图；不是开工原图）。
                var producing = e.Attempts.First(a => a.TaskId == removalTaskId);
                var input = LoadVariantOrThrow(InputVariantOf(producing), "抠图输入底图");
                var box = new BboxMask.Box(e.Bbox.X, e.Bbox.Y, e.Bbox.W, e.Bbox.H);
                var r = UiSplitViews.Compare(
                    input, box,
                    cutout, null,
                    removal, box, $"任务 {removalTaskId} 的移除结果",
                    _viewMaxEdge);
                return new ViewResult(r.Png, r.Width, r.Height, r.Panels, 0);
            }
            case "recompose":
            {
                var doc = LoadDocOrThrow(job);
                var composited = LayerDocCompositor.Compose(doc, new LayerDocCompositor.ComposeOptions
                {
                    LoadImage = url => LoadLayerPixels(job, url),
                    // 验收叠回不看编辑器里的小眼睛：拆出来的层（工作底图 + 元素层 + 文字层）全部叠上。
                    IncludeHidden = true,
                });
                var r = UiSplitViews.Recompose(sourceBytes, composited, _viewMaxEdge);
                return new ViewResult(r.Png, r.Width, r.Height, r.Panels, 0);
            }
            case "text":
            {
                var layerId = Str(args, "layerId")
                    ?? throw new InvalidOperationException("mode=text 需要 layerId（文字图层）");
                var doc = LoadDocOrThrow(job);
                var layer = FindLayer(doc, layerId)
                    ?? throw new InvalidOperationException($"图层不存在: {layerId}。{TextLayersHint(doc)}");
                if (layer.TryGetProperty("kind", out var kindEl) && kindEl.GetString() != "text")
                    throw new InvalidOperationException($"图层 {layerId} 不是文字图层");
                var url = layer.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                    ? urlEl.GetString()
                    : throw new InvalidOperationException($"图层 {layerId} 没有渲染位图");
                var rendered = LoadLayerPixels(job, url!)
                    ?? throw new InvalidOperationException($"文字渲染位图取不到: {url}");
                var x = (int)(Num(layer, "x") ?? 0);
                var y = (int)(Num(layer, "y") ?? 0);
                var w = Math.Max(1, (int)(Num(layer, "w") ?? 1));
                var h = Math.Max(1, (int)(Num(layer, "h") ?? 1));
                var r = UiSplitViews.TextCompare(sourceBytes, new BboxMask.Box(x, y, w, h), rendered, _viewMaxEdge);
                return new ViewResult(r.Png, r.Width, r.Height, r.Panels, 0);
            }
            default:
                throw new InvalidOperationException(
                    $"未知看图模式 '{mode}'（可用：source/boxes/crops/components/compare/recompose/text/background/sheet）");
        }
    }

    // ─────────────────────────── 查询装配 ───────────────────────────

    /// <summary>
    /// 查询结果（§3.3）：进度计数 + 每个元素最近一次尝试的**真实任务状态**（排队/运行/成功/失败/找不到）
    /// + 每个未做元素当前被谁挡着。「找不到」如实返回——agent 据此重新提交。
    /// </summary>
    public object StatusPayload(UiSplitSnapshot snap)
    {
        var job = snap.Job;
        var currentBackground = TryCurrentBackground(job); // 一次取定：元素参照裁片与 backgroundVariantId 同一口径
        var elements = job.Elements.Select(e =>
        {
            var last = e.LastAttempt;
            object? task = null;
            if (last is { } lastAttempt && !string.IsNullOrWhiteSpace(lastAttempt.TaskId))
                task = TaskStatusView(lastAttempt.TaskId);
            var blockers = job.Elements
                .Where(o => o.Id != e.Id && o.Z > e.Z && o.State == UiSplitJob.StateTodo
                            && new BboxMask.Box(o.Bbox.X, o.Bbox.Y, o.Bbox.W, o.Bbox.H)
                                .Intersects(new BboxMask.Box(e.Bbox.X, e.Bbox.Y, e.Bbox.W, e.Bbox.H)))
                .Select(o => o.Id).ToList();
            return new
            {
                id = e.Id,
                name = e.Name,
                category = e.Category,
                bbox = e.Bbox,
                shape = e.Shape,
                text = e.Text,
                z = e.Z,
                state = e.State,
                // 能不能抠图（与 Extract 的分类规则同源 CutoutPromptRules）：普通文字不抠图，面板据此不给抠图表单，不自己镜像分类表。
                extractable = !CutoutPromptRules.IsPlainTextCategory(e.Category),
                // 参照裁片（行缩略图与展开第一格）：有尝试 = 最近送进工作流的输入，没有 = 当前底图。口径见 RefVariantOf。
                refVariantId = RefVariantOf(e, currentBackground),
                liveState = ElementLiveState(job, e),
                // 智能重建（最近一条）：status / steps（移除链进度）/ error；没有 = null。
                rebuild = RebuildViewOf(job, e),
                // 重抠时的移除链（只读计划，按执行顺序）：非重抠 / 非已采用 = 空。抠图表单据此要求给每个的移除提示词。
                rebuildChain = (e.State == UiSplitJob.StateDone && IsRecutElement(e) ? RebuildChain(job, e) : Array.Empty<UiSplitElement>())
                    .Select(k => new { elementId = k.Id, name = k.Name, z = k.Z }).ToList(),
                attempts = e.Attempts.Select(a => AttemptPanelOf(e, a)),
                accepted = e.Accepted,
                // 已采用的结果因改框作废（落层是按旧框切的）：非 null 时该元素必须重抠，收工会被拒。
                staleAcceptedReason = StaleAcceptedReason(e),
                abandonReason = e.AbandonReason,
                lastTask = task,
                blockedBy = blockers,
                // 被抹记录（未做元素）：bbox 与这些已采用元素的贴回范围相交，底图上那块已被它们清掉。
                erasedBy = ErasedBy(job, e).Select(r => new { elementId = r.ElementId, name = r.Name, rect = r.Rect }),
            };
        }).ToList();

        // 作业级尝试（bbox 编辑、整体提取）：带真实任务状态，与元素尝试的 lastTask 同口径。
        var jobAttempts = job.JobAttempts.Select(a => new
        {
            a.Seq,
            a.Op,
            a.TaskId,
            a.SourceVariantId,
            a.Rect,
            a.Adopted,
            a.At,
            a.Note,
            lastTask = string.IsNullOrWhiteSpace(a.TaskId) ? null : TaskStatusView(a.TaskId),
        }).ToList();

        return new
        {
            jobId = job.JobId,
            screenId = job.ScreenId,
            status = job.Status,
            // 阶段（面板阶段条）：当前阶段由作业事实推出；查漏/对齐框/层级由 agent 在 plan 里声明。
            stage = StageOf(job),
            stagesDone = StageOrder.Where(s => StageCompleted(job, s)).ToArray(),
            stagesDeclared = job.StagesDeclared,
            route = new { start = job.RouteStart, costConfirmation = job.CostConfirmation },
            source = new { variantId = job.SourceVariantId, width = job.SourceW, height = job.SourceH },
            backgroundVariantId = currentBackground, // 草稿已保存/丢弃（收工/停止后）则为 null
            // 作业绑定的版本草稿：所有步骤都记在它的操作栈里；收工/停止后 committedVariantId 为保存出的新版本。
            version = new { sourceVersionKey = job.SourceVersionKey, baseLayerId = job.BaseLayerId },
            // 工作底图曾被自动从备份放回的时刻（面板据此显示一次性通知）；空 = 没发生过。
            workingBaseRestoredAt = string.IsNullOrEmpty(job.WorkingBaseRestoredAt) ? null : job.WorkingBaseRestoredAt,
            committedVariantId = string.IsNullOrEmpty(job.CommittedVariantId) ? null : job.CommittedVariantId,
            draft = _drafts.Get(KeyOf(job)) is { } draft
                ? (object)new { steps = draft.Cursor, totalSteps = draft.Steps.Count, revision = draft.Revision }
                : null,
            counts = new
            {
                total = job.Elements.Count,
                done = job.Elements.Count(e => e.State == UiSplitJob.StateDone),
                abandoned = job.Elements.Count(e => e.State == UiSplitJob.StateAbandoned),
                todo = job.Elements.Count(e => e.State == UiSplitJob.StateTodo),
                inFlight = job.Elements.Count(e => e.State == UiSplitJob.StateTodo && ElementLiveState(job, e) == "running"),
                // 改框作废、等重抠的元素数（已采用但落层按旧框切的 + 最近一次尝试作废的）。收工会被拒，别只看 done 就以为能收了。
                stale = job.Elements.Count(e => e.State != UiSplitJob.StateAbandoned
                                                && (StaleAcceptedReason(e) != null
                                                    || (e.LastAttempt is { } last && StaleReason(e, last) != null))),
            },
            // 节奏提醒（只提醒不拦）：已出结果、等你判断的元素，以及该先做什么
            pendingReview = PendingReviewIds(job),
            // 已采用元素仍挂着的待判断候选（占着用户的待审）：不要的 ui_split_discard 清掉，想换上的 ui_split_apply。
            leftoverCandidates = LeftoverCandidateIds(job),
            pacing = PacingNote(job),
            // 改框作废的元素（必须重抠）：续做时先看这里，别带着按旧框切的结果去收工。
            staleResults = StaleSummary(job),
            elements,
            jobAttempts,
            log = job.Log.TakeLast(20),
        };
    }

    /// <summary>阶段条顺序（面板）。查漏/对齐框/层级由 agent 声明，列清单/抠图/文字/收工由作业事实推出。</summary>
    public static readonly string[] StageOrder = { "list", "omission_check", "align", "layering", "cutout", "text", "finish" };

    /// <summary>某阶段是否已完成（事实或声明）。</summary>
    static bool StageCompleted(UiSplitJob job, string stage) => stage switch
    {
        "list" => job.Elements.Count > 0,
        "omission_check" or "align" or "layering" => job.StagesDeclared.Contains(stage),
        // 抠图阶段算完 = 没有未做的元素，且没有「改过框、已采用的落层按旧框切」的元素（那些必须重抠，stage 不能越过）。
        "cutout" => job.Elements.Count > 0
                    && job.Elements.All(e => e.State != UiSplitJob.StateTodo)
                    && job.Elements.All(e => StaleAcceptedReason(e) == null),
        "text" => job.Log.Any(l => l.Op == "text"),
        "finish" => job.Status == UiSplitJob.StatusDone,
        _ => false,
    };

    /// <summary>当前阶段 = 顺序里第一个未完成的阶段；全部完成 = finish。</summary>
    public string StageOf(UiSplitJob job)
        => StageOrder.FirstOrDefault(s => !StageCompleted(job, s)) ?? "finish";

    /// <summary>
    /// 一次尝试的面板视图：抠图产物 variantId、移除结果 variantId（与 compare 第四格同一查找）、派生状态、
    /// 两段提示词（取任务记录）。原字段保持不变，只补字段。
    /// </summary>
    object AttemptPanelOf(UiSplitElement e, UiSplitAttempt a)
    {
        string? cutout = a.VariantId;
        string? cutoutPrompt = null;
        string? removePrompt = null;
        var rec = string.IsNullOrWhiteSpace(a.TaskId) ? null : _tasks?.Get(a.TaskId)?.Record;
        if (rec != null)
        {
            cutoutPrompt = rec.CutoutPrompt;
            removePrompt = rec.Prompt;
            if (rec.Role == RemoveSplitRole && rec.Status == "done" && rec.ResultVariantIds.Length >= 2)
                cutout = rec.ResultVariantIds[1].ToString();
        }
        var placeRect = CandidatePlaceRectOf(e, a, rec);
        string? removal = cutout != null && TryRemovalResultOf(e, cutout, out var hit) ? hit.VariantId : null;
        return new
        {
            a.Seq,
            a.Op,
            a.TaskId,
            a.SourceVariantId,
            a.Rect,
            a.At,
            a.Note,
            variantId = cutout,
            removalVariantId = removal,
            // 候选落点（画布坐标）：待审层按它叠加抠图产物；采用时落层用的是同一个 CutoutPlaceBox。
            placeRect,
            state = AttemptStateOf(e, a),
            rejected = a.Rejected, // 用户驳回了这次结果（state=未采用）：不要再采它，按需重抠
            staleReason = StaleReason(e, a), // 非 null = 元素改过框/形状，这次抠图作废（state=已失效），必须重抠
            cutoutPrompt,
            removePrompt,
            removeCropExpand = a.RemoveCropExpand, // 这次抠图用的外扩倍数（展开表单滑条以它为初值）；null = 模板默认
            cutoutCropExpand = a.CutoutCropExpand,
            viewedAt = a.ViewedAt, // agent 看过这次结果（compare）的时刻；null = 还没看过。可选字段，前端以后用。
        };
    }

    /// <summary>任务的展示视图：真实状态从 tasks 表现取；找不到如实标 not_found（元素尝试与作业级尝试共用）。</summary>
    object TaskStatusView(string taskId)
    {
        var t = _tasks?.Get(taskId);
        if (t == null)
            return new { taskId, status = "not_found", note = "任务记录找不到，需要重新提交" };
        return new
        {
            taskId,
            status = t.Status.ToString().ToLowerInvariant(),
            error = t.Record?.Error,
            resultVariantIds = t.Record?.ResultVariantIds.Select(v => v.ToString()).ToArray(),
        };
    }

    /// <summary>元素的展示态（进行中不落库，由最近一次尝试的任务状态现派生）。</summary>
    public string ElementLiveState(UiSplitJob job, UiSplitElement e)
    {
        // 智能重建进行中：目标元素与移除链上的元素都视为进行中（面板据此转圈）。
        if (job.Rebuilds.Any(r => r.Status == UiSplitRebuild.StatusRunning
                                  && (r.ElementId == e.Id || r.Steps.Any(s => s.ElementId == e.Id))))
            return "running";
        if (e.State != UiSplitJob.StateTodo) return e.State;
        var last = e.LastAttempt;
        if (last == null || string.IsNullOrWhiteSpace(last.TaskId)) return "todo";
        var t = _tasks?.Get(last.TaskId);
        if (t == null) return "todo"; // 任务丢了 = 等待重提，不是进行中
        return t.Status is Tasks.TaskStatus.Done or Tasks.TaskStatus.Failed or Tasks.TaskStatus.Cancelled
            ? "todo"
            : "running";
    }

    /// <summary>元素最近一次**有产物**的尝试的抠图变体（compare 用）；没有返回 null。</summary>
    string? LatestCutoutVariant(UiSplitJob job, UiSplitElement e)
    {
        for (var i = e.Attempts.Count - 1; i >= 0; i--)
        {
            var a = e.Attempts[i];
            if (!string.IsNullOrWhiteSpace(a.VariantId)) return a.VariantId;
            if (string.IsNullOrWhiteSpace(a.TaskId)) continue;
            var rec = _tasks?.Get(a.TaskId)?.Record;
            if (rec == null || !string.Equals(rec.Status, "done", StringComparison.Ordinal)) continue;
            if (rec.Role == RemoveSplitRole && rec.ResultVariantIds.Length >= 2)
                return rec.ResultVariantIds[1].ToString();
            if (rec.ResultVariantIds.Length == 1)
                return rec.ResultVariantIds[0].ToString();
        }
        return null;
    }

    /// <summary>
    /// 抠图产物所属那次移除尝试的移除结果（compare 第四格用）：在元素的尝试里按任务回执对位——
    /// remove_split 任务的 ResultVariantIds[1] 是抠图、[0] 是「移除后的整帧图」。同一元素多次尝试时各取各自那次。
    /// 对不上 = 明确报错，不退回当前底图（§20：不拿别的东西冒充）。返回 (移除结果变体, 任务号)。
    /// </summary>
    (string VariantId, string TaskId) RemovalResultOf(UiSplitElement e, string cutoutVariantId)
    {
        if (TryRemovalResultOf(e, cutoutVariantId, out var hit)) return hit;
        throw new InvalidOperationException(
            $"元素 {e.Id} 的抠图产物 {cutoutVariantId} 找不到对应的移除结果（该尝试的任务记录不在或没有移除产物），" +
            "无法对比第四格；请重提抠图或给能对上的 variantId");
    }

    /// <summary>
    /// 抠图层落点（画布坐标）——采用落层与待审候选的**唯一**计算口径（§18）。
    /// 移除拆图任务（rec 非 null）= 用回执裁剪框（抠图产物就是那么大）；组件切片（rec = null）= 元素自身框。
    /// 移除拆图记录缺裁剪框 = 如实报错：抠图产物是裁剪块的尺寸，硬塞进元素框会被压缩、补图范围也跟着错位。
    /// </summary>
    internal static UiSplitBbox CutoutPlaceBox(UiSplitElement element, Tasks.GenerateRecord? rec)
    {
        if (rec == null) return element.Bbox;
        if (rec is { CropX: { } cx, CropY: { } cy, CropW: { } cw, CropH: { } ch })
            return UiSplitBbox.From(cx, cy, cw, ch);
        throw new InvalidOperationException(
            $"任务 {rec.TaskId} 的记录没有工作流回执的裁剪框，抠图落点与补图范围无从确定；请重提该元素的抠图");
    }

    /// <summary>
    /// 采纳写回工作底图的唯一范围解析口径（发图逻辑与贴回逻辑严格同框，与抠图产物 alpha 彻底解耦）：
    /// 1. 优先取任务回执的 <c>RemoveCropX/Y/W/H</c>（真实发给移除模型的裁剪外扩框 <c>RemoveMask</c>）；
    /// 2. 老任务 / 测试 stub 未填 <c>RemoveCrop*</c> 时：
    ///    - 若 <c>attempt.RemoveCropExpand</c> 未覆盖或等于 <c>attempt.CutoutCropExpand</c>，直接用 <c>layerBox</c>（= <c>rec.Crop*</c>）；
    ///    - 否则按 <see cref="ModelScopeSplit.ExpandMask"/> 推导移除外扩框并与 <c>layerBox</c> 合并；
    /// 3. 最终钳入底图尺寸 <c>(bgW, bgH)</c>。
    /// </summary>
    internal static BboxMask.Box RemovePasteBox(
        UiSplitElement element, UiSplitAttempt attempt, Tasks.GenerateRecord rec, int bgW, int bgH)
    {
        if (rec.RemoveCropX is { } rx && rec.RemoveCropY is { } ry
            && rec.RemoveCropW is > 0 and var rw && rec.RemoveCropH is > 0 and var rh)
        {
            var raw = new BboxMask.Box(rx, ry, rw, rh);
            return raw.ClampTo(bgW, bgH)
                ?? throw new InvalidOperationException(
                    $"任务 {rec.TaskId} 的移除外扩框 ({rx},{ry},{rw}x{rh}) 完全落在底图 {bgW}x{bgH} 之外");
        }

        var layerBox = BoxOf(CutoutPlaceBox(element, rec));
        var sameAsCutout = attempt.RemoveCropExpand == null
            || (attempt.CutoutCropExpand != null
                && Math.Abs(attempt.RemoveCropExpand.Value - attempt.CutoutCropExpand.Value) < 1e-9);
        BboxMask.Box resolved;
        if (sameAsCutout)
        {
            resolved = layerBox;
        }
        else
        {
            var frameBox = attempt.FrameAtSubmit is { W: > 0, H: > 0 } fs
                ? BoxOf(fs)
                : BoxOf(element.Bbox);
            var growPx = Math.Max(0, attempt.MaskGrowPx ?? DefaultMaskGrowPx);
            var editBox = frameBox.Inflate(growPx).ClampTo(bgW, bgH) ?? layerBox;
            var removeExpanded = ComfyUiShared.ExpandMask(editBox, bgW, bgH, attempt.RemoveCropExpand!.Value);
            resolved = UnionBox(removeExpanded, layerBox)!.Value;
        }
        return resolved.ClampTo(bgW, bgH)
            ?? throw new InvalidOperationException(
                $"任务 {rec.TaskId} 的贴回范围 ({resolved.X},{resolved.Y},{resolved.W}x{resolved.H}) 完全落在底图 {bgW}x{bgH} 之外");
    }

    /// <summary>
    /// 一次尝试的候选落点（面板待审层用）：任务已完成且有抠图产物时 = CutoutPlaceBox（与采用落层同一函数）；
    /// 组件切片 = 元素自身框；还没完成/失败 = null（落点要等回执）。
    /// </summary>
    UiSplitBbox? CandidatePlaceRectOf(UiSplitElement e, UiSplitAttempt a, Tasks.GenerateRecord? rec)
    {
        if (a.Op == "component" && !string.IsNullOrWhiteSpace(a.VariantId)) return CutoutPlaceBox(e, null);
        if (rec == null || rec.Status != "done") return null;
        if (rec.Role != RemoveSplitRole || rec.ResultVariantIds.Length < 2) return null;
        // 缺裁剪框的记录没有可信落点：面板不摆候选（采用时 CutoutPlaceBox 如实报错）。
        if (rec.CropX == null || rec.CropY == null || rec.CropW == null || rec.CropH == null) return null;
        return CutoutPlaceBox(e, rec);
    }

    /// <summary>同 RemovalResultOf 的查找，对不上返回 false（面板逐次尝试标注用，不抛错）。</summary>
    bool TryRemovalResultOf(UiSplitElement e, string cutoutVariantId, out (string VariantId, string TaskId) hit)
    {
        foreach (var a in e.Attempts)
        {
            hit = default;
            if (string.IsNullOrWhiteSpace(a.TaskId)) continue;
            var rec = _tasks?.Get(a.TaskId)?.Record;
            if (rec == null || rec.Role != RemoveSplitRole || rec.ResultVariantIds.Length < 2) continue;
            if (!string.Equals(rec.ResultVariantIds[1].ToString(), cutoutVariantId, StringComparison.Ordinal)) continue;
            hit = (rec.ResultVariantIds[0].ToString(), a.TaskId);
            return true;
        }
        hit = default;
        return false;
    }

    /// <summary>
    /// 一次尝试在面板上的状态（派生，不落库）：在抠 / 失败 / 已采用 / 被新尝试替换 / 未采用 / 待判断。
    /// 任务态取 tasks 表；采用态取元素当前采用与尝试上的 Adopted 记号。
    /// </summary>
    /// <summary>最近一次尝试已出结果、等 agent 判断的元素 id（与面板「待判断」同一判定）。</summary>
    public IReadOnlyList<string> PendingReviewIds(UiSplitJob job)
        => job.Elements
            .Where(e => e.State == UiSplitJob.StateTodo && e.LastAttempt is { } a && AttemptStateOf(e, a) == "待判断")
            .Select(e => e.Id)
            .ToList();

    /// <summary>
    /// 节奏提醒文案（extract/status 返回里带上）：显卡一个个出图，出一个看一个；有待判断的就先处理，不要干等整批。
    /// 只是提醒，不拦任何操作（用户：「gpu出图是一个个出的并不需要整体出来才验收」）。
    /// </summary>
    public string PacingNote(UiSplitJob job)
    {
        var leftovers = LeftoverCandidateIds(job);
        var note = PacingBase(job);
        // 已采用元素挂着的待审候选不拦任何操作，但一直占着用户的待审：附在任何节奏提醒后面，不抢主提醒。
        return leftovers.Count == 0
            ? note
            : note + $" 另：{string.Join("、", leftovers)} 已采用却还挂着一个没处理的待审候选——不要的用 ui_split_discard 清掉（不动已采用的结果），想换上的 ui_split_apply，别留着占用户的待审。";
    }

    string PacingBase(UiSplitJob job)
    {
        var pending = PendingReviewIds(job);
        var inFlight = job.Elements.Count(e => e.State == UiSplitJob.StateTodo && ElementLiveState(job, e) == "running");
        // 改框作废优先说：这些元素不重抠就收不了工，别被「没在跑、没待判断」误当成都做完了。
        var stale = StaleSummary(job);
        if (stale.Count > 0)
            return $"有 {stale.Count} 个元素改过框/形状、旧抠图已失效：必须用 ui_split_extract 重抠（已采用的可重抠），否则不能采用、也不能收工。" +
                   (pending.Count > 0 ? $"另还有 {pending.Count} 个结果已出、等你判断（{string.Join("、", pending)}）。" : "") +
                   (inFlight > 0 ? $"显卡上另有 {inFlight} 个在跑。" : "");
        if (pending.Count > 0)
            return $"有 {pending.Count} 个结果已出、等你判断（{string.Join("、", pending)}）：现在就逐个 compare 看这一次、合格的采用（可同一轮连发多个 ui_split_apply），" +
                   (inFlight > 0 ? $"显卡上还有 {inFlight} 个在跑，不用等它们——" : "") +
                   "出一个看一个，不要等整批出完、不要停下来干等。";
        if (inFlight > 0)
            return $"显卡上有 {inFlight} 个在跑、暂无待判断结果：先做不占显卡的活（文字图层、改字号、查漏、写下一批提示词、回看已采用的），" +
                   "手上没活了就等约 10 秒再查一次状态（本地一个任务约十几秒，不要一等几分钟）；任务一个个完成，每完成一个就能先看。";
        return "没有在跑的任务：按清单提交下一批（框不重叠的同层元素一次全交）。";
    }

    string AttemptStateOf(UiSplitElement e, UiSplitAttempt a)
    {
        var status = string.IsNullOrWhiteSpace(a.TaskId) ? null : _tasks?.Get(a.TaskId);
        if (status == null && !string.IsNullOrWhiteSpace(a.TaskId)) return "失败";
        if (status != null && status.Status is Tasks.TaskStatus.Failed or Tasks.TaskStatus.Cancelled) return "失败";
        // 改框作废优先于一切后续态：在抠的、待判断的、已采用的都一样——产物是按旧框切的。
        if (StaleReason(e, a) != null) return "已失效";
        if (status != null && status.Status is not (Tasks.TaskStatus.Done)) return "在抠";
        if (e.Accepted?.Seq == a.Seq) return "已采用";
        if (a.Adopted) return "被新尝试替换";
        if (e.State == UiSplitJob.StateAbandoned) return "未采用";
        if (a.Rejected) return "未采用"; // 用户在待审里驳回：不再待判断，元素回到待做
        return ReferenceEquals(e.LastAttempt, a) ? "待判断" : "未采用";
    }

    /// <summary>
    /// 读 ui_split_view 的 region 参数（顶层 {x,y,w,h}，不是 bbox 包装）。缺省 = null（整图）；
    /// 给了但缺字段 = 直接报错，不静默当整图（否则模型以为在看放大区域，其实看的是整张）。
    /// </summary>
    public static BboxMask.Box? ReadRegionArg(JsonElement args)
    {
        if (!args.TryGetProperty("region", out var rg) || rg.ValueKind == JsonValueKind.Null) return null;
        var x = Num(rg, "x");
        var y = Num(rg, "y");
        var w = Num(rg, "w");
        var h = Num(rg, "h");
        if (x == null || y == null || w == null || h == null)
            throw new InvalidOperationException("region 需要 x/y/w/h 四个数字（原图像素）");
        return new BboxMask.Box((int)Math.Round(x.Value), (int)Math.Round(y.Value),
            Math.Max(1, (int)Math.Round(w.Value)), Math.Max(1, (int)Math.Round(h.Value)));
    }

    // ─────────────────────────── 内部 ───────────────────────────

    /// <summary>按 taskId 在作业里找尝试：先作业级，再元素级。owner 为元素尝试所属元素（作业级为 null）。</summary>
    static UiSplitAttempt? FindAttemptByTask(UiSplitJob job, string taskId, out UiSplitElement? owner)
    {
        owner = null;
        var hit = job.JobAttempts.FirstOrDefault(a => a.TaskId == taskId);
        if (hit != null) return hit;
        foreach (var e in job.Elements)
        {
            var a = e.Attempts.FirstOrDefault(x => x.TaskId == taskId);
            if (a == null) continue;
            owner = e;
            return a;
        }
        return null;
    }

    /// <summary>任务是否仍在进行中（非终态 = 排队/运行/下载中）。找不到任务记录视为不在途。</summary>
    bool IsTaskInFlight(string taskId)
    {
        var t = _tasks?.Get(taskId);
        if (t == null) return false;
        return t.Status is not (Tasks.TaskStatus.Done or Tasks.TaskStatus.Failed or Tasks.TaskStatus.Cancelled);
    }

    /// <summary>
    /// 作业里仍在进行中的尝试及其框（原图像素，不外扩）。元素尝试框 = 登记的 Rect，没有则取元素 bbox；
    /// 作业级尝试框 = 登记的 Rect（整体提取登记的是整图，没登记就按整图算）。
    /// </summary>
    List<(string Label, string TaskId, BboxMask.Box Range)> InFlightRanges(UiSplitJob job, int w, int h)
    {
        var result = new List<(string Label, string TaskId, BboxMask.Box Range)>();
        foreach (var e in job.Elements)
        {
            foreach (var a in e.Attempts)
            {
                if (string.IsNullOrWhiteSpace(a.TaskId) || !IsTaskInFlight(a.TaskId)) continue;
                result.Add(($"{e.Id} {e.Name}", a.TaskId, BoxOf(a.Rect ?? e.Bbox)));
            }
        }
        foreach (var a in job.JobAttempts)
        {
            if (string.IsNullOrWhiteSpace(a.TaskId) || !IsTaskInFlight(a.TaskId)) continue;
            result.Add(($"作业级 {a.Op}", a.TaskId, BoxOf(a.Rect ?? UiSplitBbox.From(0, 0, w, h))));
        }
        // 智能重建进行中：目标框与移除链各框都占住（推进期间不许别的抠图/编辑挖它们）。
        foreach (var r in job.Rebuilds.Where(r => r.Status == UiSplitRebuild.StatusRunning))
        {
            var taskId = r.Steps.FirstOrDefault(s => s.Status == "running")?.TaskId ?? "";
            foreach (var id in new[] { r.ElementId }.Concat(r.Steps.Select(s => s.ElementId)))
            {
                var el = job.Elements.FirstOrDefault(e => e.Id == id);
                if (el == null) continue;
                result.Add(($"智能重建 {r.ElementId}", taskId, BoxOf(el.Bbox)));
            }
        }
        return result;
    }

    /// <summary>
    /// 当前底图的唯一来源 = 草稿：作业开工时记下的底图层（BaseLayerId）那一层的像素引用。
    /// 人在编辑器里直接改过草稿底图，这里读到的就是改过的。草稿已保存/丢弃则返回 null。
    /// </summary>
    string? TryCurrentBackground(UiSplitJob job)
    {
        var draft = _drafts.Get(KeyOf(job));
        if (draft == null) return null;
        using var parsed = JsonDocument.Parse(draft.Doc);
        if (!parsed.RootElement.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var l in layers.EnumerateArray())
        {
            if (l.ValueKind != JsonValueKind.Object) continue;
            if (!l.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String
                || idEl.GetString() != job.BaseLayerId)
                continue;
            var url = l.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            return VariantOfLayerUrl(job, url);
        }
        return null;
    }

    /// <summary>当前底图（必须取得到）：底图层不在或像素不是资产引用则如实报错，不回退到原图。</summary>
    string CurrentBackground(UiSplitJob job)
    {
        if (TryCurrentBackground(job) is { } bg) return bg;
        // 工作底图不在草稿里：先试着从后台备份放回（§C）；放回了就用放回后的底图（作业底图层 id 可能已随之更新）。
        ReconcileWorkingBase(job);
        if (TryCurrentBackground(job) is { } restored) return restored;
        // 草稿还在、但工作底图层不在了，且备份也没有：只陈述事实（可能是撤销到开工前，也可能是被删），明确报错，不静默重建（§20）。
        if (_drafts.Get(KeyOf(job)) is { } draft && FindLayer(draft.Doc, job.BaseLayerId) == null)
            throw new InvalidOperationException(MissingWorkingBaseMessage);
        throw new InvalidOperationException(
            $"草稿里底图层 {job.BaseLayerId} 取不到资产引用（层被删或像素不是资产图），无法作为拆 UI 底图");
    }

    /// <summary>
    /// 图层 url → 变体 id：经仓库唯一的引用解析（裸 id 与 /api/gen?id= 两种形态都认，含前端百分号编码）；
    /// 不是资产引用返回 null。
    /// </summary>
    static string? VariantOfGenUrl(string? url) => VariantRefResolver.VariantIdOfRef(url);

    /// <summary>
    /// 草稿层 url → 变体 id（拆 UI 作为输入图使用的口径）：资产引用直接认；草稿像素块（draft-blob:，编辑器合并/画笔/蒙版写下的未登记像素）
    /// 经 <see cref="DraftBlobAssets"/> 登记为图层资产后取其变体 id。登记幂等，不写回草稿、不进操作栈。
    /// 其余形态（路径等）不是资产引用，返回 null。
    /// </summary>
    string? VariantOfLayerUrl(UiSplitJob job, string? url)
    {
        if (url == null || !url.StartsWith(LayerDraftService.BlobRefPrefix, StringComparison.Ordinal))
            return VariantOfGenUrl(url);
        var blobs = _blobs ?? throw new InvalidOperationException("资产通道未装配，无法登记草稿像素块" + DeployIssue);
        var (variantId, created) = blobs.RegisterLayerBlob(KeyOf(job), url[LayerDraftService.BlobRefPrefix.Length..]);
        if (created)
            PipeLog.Info(Module, $"工作底图是草稿像素块，已登记为图层资产 job={job.JobId} variant={variantId}");
        return variantId;
    }

    static void RequireRunning(UiSplitJob job)
    {
        if (job.Status == UiSplitJob.StatusStopped)
            throw new InvalidOperationException("任务已停止（人在编辑器里点了停止；人让继续时经 ui_split_start 恢复）");
        if (job.Status == UiSplitJob.StatusDone)
            throw new InvalidOperationException("任务已完成收工，不再接受变更");
        if (job.Status == UiSplitJob.StatusDiscarded)
            throw new InvalidOperationException("作业已丢弃（草稿被丢弃或从头来），不再接受变更；要重新开工用 ui_split_start");
    }

    string NextElementId(IReadOnlyList<UiSplitElement> elements)
    {
        var max = 0;
        foreach (var e in elements)
            if (e.Id.Length > 1 && e.Id[0] == 'e' && int.TryParse(e.Id[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                max = Math.Max(max, n);
        return "e" + (max + 1).ToString("00", CultureInfo.InvariantCulture);
    }

    VariantId SaveJobVariant(UiSplitJob job, string prefix, byte[] bytes)
    {
        if (_assets == null) throw new InvalidOperationException("资产通道未装配" + DeployIssue);
        return _assets.Save(job.ScreenId, job.JobId,
            $"{prefix}_{Guid.NewGuid().ToString("N")[..8]}", 0, bytes, "png");
    }

    byte[] LoadVariantOrThrow(string variantId, string label)
    {
        if (_assets == null) throw new InvalidOperationException("资产通道未装配" + DeployIssue);
        VariantId id;
        try
        {
            id = VariantId.Parse(variantId);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{label}变体 id 无法解析: '{variantId}'（{ex.Message}）");
        }
        var bytes = _assets.Load(id)
            ?? throw new InvalidOperationException($"{label}字节取不到: {variantId}（文件可能被清理，如实报给用户）");
        return bytes;
    }

    /// <summary>
    /// 看图用的层像素读取：草稿像素块（draft-blob:）直接读块字节（只读，不登记）；块文件缺失如实报错，不静默给空层；
    /// 其余按资产引用读，取不到返回 null（由合成器报出该层缺图）。
    /// </summary>
    byte[]? LoadLayerPixels(UiSplitJob job, string url)
    {
        if (url.StartsWith(LayerDraftService.BlobRefPrefix, StringComparison.Ordinal))
        {
            var blobs = _blobs ?? throw new InvalidOperationException("资产通道未装配，无法读取草稿像素块" + DeployIssue);
            var hash = url[LayerDraftService.BlobRefPrefix.Length..];
            return blobs.ReadBlob(KeyOf(job), hash)
                   ?? throw new InvalidOperationException($"草稿像素块缺失: {url}（screen {job.ScreenId}，看图取不到该层像素）");
        }
        return LoadByUrl(url);
    }

    byte[]? LoadByUrl(string url)
    {
        // 经唯一的引用解析取变体 id（裸 id / /api/gen?id= / 前端编码形态都认）。
        var id = VariantRefResolver.VariantIdOfRef(url);
        if (id == null) return null;
        try
        {
            return _assets?.Load(VariantId.Parse(id));
        }
        catch
        {
            return null;
        }
    }

    static string GenUrl(string variantId) => "/api/gen?id=" + variantId;

    (int W, int H) ReadDims(byte[] bytes)
        => ImageDims.TryRead(bytes) is { } d ? (d.W, d.H)
            : throw new InvalidOperationException("图片尺寸解析失败（字节不是可识别的图片）");

    /// <summary>底图层 id：文档里名为「底图」的层；没有则取最底层（layers[0]，数组靠前 = 更靠下）。</summary>
    static string BaseLayerIdOf(string docJson)
    {
        // 拆 UI 工作底图优先（开工复制过的文档：原图在最下面，不能再当底图取）。
        if (LayerDocOps.IdOfRole(docJson, LayerDocOps.RoleSplitWorkingBase) is { } working) return working;
        using var doc = JsonDocument.Parse(docJson);
        if (!doc.RootElement.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("草稿图层文档缺少 layers，无法定位底图层");
        string? first = null;
        foreach (var l in layers.EnumerateArray())
        {
            if (l.ValueKind != JsonValueKind.Object || !l.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                continue;
            var id = idEl.GetString()!;
            first ??= id;
            if (l.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String && nameEl.GetString() == "底图")
                return id;
        }
        return first ?? throw new InvalidOperationException("草稿图层文档里没有带 id 的图层，无法定位底图层");
    }

    // ─────────────────────────── 工作底图后台备份与自动放回（§C） ───────────────────────────

    /// <summary>草稿文档每次写入后的通知（<see cref="ILayerDraftWriteObserver"/>）：该草稿上活着的作业据此维护备份、丢了底图就放回。</summary>
    public void OnDraftWritten(LayerDraftKey key, LayerDraft draft) => ReconcileDraft(key, draft);

    /// <summary>草稿上每个活着的作业（running / stopped）各对账一次工作底图（见 <see cref="ReconcileWorkingBase"/>）。</summary>
    void ReconcileDraft(LayerDraftKey key, LayerDraft? draft = null)
    {
        foreach (var row in _store.ListUiSplitJobs(key.ScreenId, key.VersionKey))
        {
            if (row.Status != UiSplitJob.StatusRunning && row.Status != UiSplitJob.StatusStopped) continue;
            ReconcileWorkingBase(row.ToJob(), draft);
        }
    }

    /// <summary>
    /// 工作底图备份与自动放回（唯一实现）。以作业库里的最新状态为准（调用方持有的快照可能已过期）：
    /// - 草稿还有原图层（开工过）且工作底图在 → 备份跟到最新（只在变了时写）；
    /// - 原图层在、工作底图不在 → 备份有就从备份放回；没有备份就先从草稿历史补种再放回；两者都没有 → 不动，
    ///   由调用方走原有的 MissingWorkingBase 报错；
    /// - 没有原图层（撤销到开工前）→ 什么都不做：不放回、备份也不动。
    /// 调用方传入的 job 对象会同步底图层 id 与备份字段（同一请求里后续步骤读它）。
    /// </summary>
    void ReconcileWorkingBase(UiSplitJob job, LayerDraft? draft = null)
    {
        var latest = _store.GetUiSplitJob(job.ScreenId, job.JobId)?.ToJob();
        if (latest == null) return;
        if (latest.Status != UiSplitJob.StatusRunning && latest.Status != UiSplitJob.StatusStopped) return;
        var key = KeyOf(latest);
        draft ??= _drafts.Get(key);
        if (draft == null || !LayerDocOps.HasSplitOriginal(draft.Doc)) return;

        if (LayerDocOps.WorkingBaseSnapshotOf(draft.Doc) is { } now)
        {
            SyncBackupFields(RefreshBackup(latest, now), job);
            return;
        }

        var seeded = latest.WorkingBaseBackupJson == null;
        string? backupJson = latest.WorkingBaseBackupJson;
        var backupIndex = latest.WorkingBaseBackupIndex;
        if (seeded)
        {
            var seed = SeedFromHistory(draft);
            if (seed != null)
            {
                backupJson = seed.LayerJson;
                backupIndex = seed.Index;
            }
        }
        if (backupJson == null)
        {
            PipeLog.Warn(Module, $"工作底图不在草稿里且作业 {latest.JobId} 没有备份，草稿历史里也找不到，无法放回");
            return;
        }
        RestoreWorkingBase(latest, key, (backupJson, backupIndex), seeded);
        SyncBackupFields(latest, job);
    }

    /// <summary>工作底图在草稿里：备份若与它不同（内容或下标）才静默刷新到作业上。返回最新作业。</summary>
    UiSplitJob RefreshBackup(UiSplitJob latest, LayerDocOps.WorkingBaseSnapshot now)
        => MutateSilently(latest.ScreenId, latest.JobId, j =>
        {
            if (j.WorkingBaseBackupJson == now.LayerJson && j.WorkingBaseBackupIndex == now.Index) return false;
            j.WorkingBaseBackupJson = now.LayerJson;
            j.WorkingBaseBackupIndex = now.Index;
            return true;
        }).Job;

    /// <summary>
    /// 从备份放回工作底图（无步写：不进操作栈、不动游标，否则撤销会把它再删一次、循环放回，还会截断重做分支）。
    /// 写草稿（播 drafts 事件）→ 作业记底图 id 与备份（播 uisplit 事件）→ 操作记录留痕（面板「操作记录」可见）。
    /// 并发下若别的写入已放回，就只同步指针（不记通知）。结果同步进 latest。
    /// </summary>
    void RestoreWorkingBase(UiSplitJob latest, LayerDraftKey key, (string LayerJson, int Index) backup, bool seeded)
    {
        var write = _drafts.WriteDocNoStep(key,
            doc => LayerDocOps.WorkingBaseSnapshotOf(doc) != null
                ? null // 别的写入已经放回：不重复插
                : LayerDocOps.RestoreWorkingBase(doc, backup.LayerJson, backup.Index).DocJson,
            $"放回工作底图 {latest.JobId}");
        if (write.Outcome == LayerDraftOutcome.NotFound) return; // 草稿已丢弃，作业随之作废，无处放回
        if (write.Outcome == LayerDraftOutcome.Conflict)
            throw new InvalidOperationException("工作底图放回连续撞版本，稍后重试");

        var after = LayerDocOps.WorkingBaseSnapshotOf(write.Draft!.Doc)
                    ?? throw new InvalidOperationException("工作底图放回后草稿里仍找不到它（内部不一致）");
        var restored = write.Outcome == LayerDraftOutcome.Ok;
        var at = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        Func<UiSplitJob, bool> apply = j =>
        {
            j.BaseLayerId = after.Id;
            j.WorkingBaseBackupJson = after.LayerJson;
            j.WorkingBaseBackupIndex = after.Index;
            if (restored) j.WorkingBaseRestoredAt = at;
            return true;
        };
        var saved = restored
            ? Mutate(latest.ScreenId, latest.JobId, apply, SystemBackupActor, "restore",
                note: $"工作底图不在草稿里（被删除或被撤销），已从后台备份放回：图层 {after.Id}，位于第 {after.Index} 层" +
                      (seeded ? "（备份由草稿历史补种）" : ""))
            : MutateSilently(latest.ScreenId, latest.JobId, apply);
        PipeLog.Info(Module, $"工作底图放回 job={latest.JobId} layer={after.Id} index={after.Index} seeded={seeded} restored={restored}");
        SyncBackupFields(saved.Job, latest);
    }

    /// <summary>老作业没有备份：从游标处往回扫草稿历史，每步先看 DocAfter 再看 DocBefore，第一个带工作底图的快照即补种值。</summary>
    static LayerDocOps.WorkingBaseSnapshot? SeedFromHistory(LayerDraft draft)
    {
        for (var i = draft.Cursor - 1; i >= 0; i--)
        {
            var step = draft.Steps[i];
            if (LayerDocOps.WorkingBaseSnapshotOf(step.DocAfter) is { } after) return after;
            if (LayerDocOps.WorkingBaseSnapshotOf(step.DocBefore) is { } before) return before;
        }
        return null;
    }

    /// <summary>收工 / 丢弃：清空备份（作业不再活着，备份没有用处）。</summary>
    static void ClearWorkingBaseBackup(UiSplitJob job)
    {
        job.WorkingBaseBackupJson = null;
        job.WorkingBaseBackupIndex = 0;
    }

    /// <summary>把最新作业上的底图指针与备份字段同步到调用方持有的对象（只同步这四项，其余字段不动）。</summary>
    static void SyncBackupFields(UiSplitJob from, UiSplitJob to)
    {
        to.BaseLayerId = from.BaseLayerId;
        to.WorkingBaseBackupJson = from.WorkingBaseBackupJson;
        to.WorkingBaseBackupIndex = from.WorkingBaseBackupIndex;
        to.WorkingBaseRestoredAt = from.WorkingBaseRestoredAt;
    }

    static LayerDraftKey KeyOf(UiSplitJob job)
        => new(job.ScreenId, job.SourceVersionKey);

    /// <summary>
    /// 作业的图层文档：进行中读它所在版本的草稿；收工 / 停止后草稿已保存并删除，读保存落下的那一版（CommittedVariantId）。
    /// 两者都没有 = 如实报，不静默重建。
    /// </summary>
    string LoadDocOrThrow(UiSplitJob job)
    {
        if (_drafts.Get(KeyOf(job))?.Doc is { } draftDoc) return draftDoc;
        if (!string.IsNullOrEmpty(job.CommittedVariantId))
        {
            // 保存落下的版本行带整份图层文档（图层属于版本）；按保存出的合成图变体定位那一版。
            var version = _store.ListVersions(job.ScreenId)
                .FirstOrDefault(v => string.Equals(v.VariantId, job.CommittedVariantId, StringComparison.Ordinal));
            if (version?.LayerDoc is { Length: > 0 }) return version.LayerDoc;
            throw new InvalidOperationException($"作业 {job.JobId} 保存落下的版本 {job.CommittedVariantId} 不在版本表里或没有图层");
        }
        throw new InvalidOperationException($"作业 {job.JobId} 所在版本的草稿不存在（被丢弃且未保存）");
    }

    /// <summary>测试与 HTTP 面板读作业草稿图层文档原文的公开口（写入只走草稿步骤）。</summary>
    public string GetLayerDocJson(UiSplitSnapshot snap) => LoadDocOrThrow(snap.Job);

    /// <summary>
    /// 在作业的版本草稿上记一步（操作栈里的一个独立步骤）。transform 基于草稿当前文档算出 docAfter；
    /// 撞 CAS（有人先写了草稿）就按最新文档重算重试——步骤内容必须始终基于它真正的前一版。
    /// </summary>
    LayerDraft RecordStep(UiSplitJob job, string actor, string label, Func<string, string> transform)
        => RecordStepOn(KeyOf(job), job.JobId, actor, label, transform);

    /// <summary>按草稿键记步（开工时作业尚未建成，也要记；owner 只用于报错文案）。</summary>
    LayerDraft RecordStepOn(LayerDraftKey key, string owner, string actor, string label, Func<string, string> transform)
    {
        for (var attempt = 0; attempt < MaxCasRetries; attempt++)
        {
            var draft = _drafts.Get(key)
                ?? throw new InvalidOperationException($"{owner} 所在版本的草稿不存在，无法记步");
            var docAfter = transform(draft.Doc);
            var result = _drafts.PushStep(key, draft.Revision, actor, label, docAfter);
            if (result.Outcome == LayerDraftOutcome.Ok && result.Draft != null) return result.Draft;
            if (result.Outcome == LayerDraftOutcome.NotFound)
                throw new InvalidOperationException($"{owner} 的草稿在记步时被丢弃");
            Thread.Sleep(20); // 撞版本：重读后按最新文档重算
        }
        throw new InvalidOperationException(
            $"拆 UI 草稿记步连续 {MaxCasRetries} 次撞版本（并发修改激烈），稍后重试");
    }

    /// <summary>
    /// 收工/停止共用：把作业的版本草稿保存为新版本一次。草稿没有任何已应用步骤 = 不出版本，返回 null。
    /// 保存的业务规则（合成、登记、写版本表、删草稿）全在 ScreenVersionSaver，这里只调它。
    /// </summary>
    string? CommitDraft(UiSplitJob job)
    {
        // 草稿已应用的步骤只有「开工复制底图」一步（没有任何其它改动）：不保存、不出版本，并把这一步丢掉（删草稿 = 回到开工前）。
        // 理由：流水线禁止为一个什么都没改的作业爆增版本；下次开工/继续会重新复制一次底图。
        if (IsCopyOnlyDraft(KeyOf(job)))
        {
            _drafts.Delete(KeyOf(job));
            PipeLog.Info(Module, $"commit {job.JobId}: 草稿只有开工复制底图一步，丢弃该步、不出版本");
            return null;
        }
        var result = _saver.Save(job.ScreenId, job.SourceVersionKey);
        return result.NoChange ? null : result.VariantId;
    }

    /// <summary>草稿已应用的步骤只有一步且是开工复制底图（Cursor=1）。</summary>
    bool IsCopyOnlyDraft(LayerDraftKey key)
        => _drafts.Get(key) is { Cursor: 1, Steps: { Count: >= 1 } steps } && steps[0].Label == SplitCopyStepLabel;

    /// <summary>从图层文档里按 id 找一层（JsonElement，未命中 null）。</summary>
    static JsonElement? FindLayer(string docJson, string layerId)
    {
        using var doc = JsonDocument.Parse(docJson);
        if (!doc.RootElement.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var l in layers.EnumerateArray())
        {
            if (l.ValueKind != JsonValueKind.Object) continue;
            if (l.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && idEl.GetString() == layerId)
                return l.Clone();
        }
        return null;
    }

    /// <summary>从图层文档里按名字找所有同名层（文档顺序；没有返回空表）。元素↔图层的对应只认名字，靠它定位。</summary>
    static List<JsonElement> FindLayersByName(string docJson, string name)
    {
        using var doc = JsonDocument.Parse(docJson);
        var found = new List<JsonElement>();
        if (!doc.RootElement.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array)
            return found;
        foreach (var l in layers.EnumerateArray())
        {
            if (l.ValueKind != JsonValueKind.Object) continue;
            if (l.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String && nameEl.GetString() == name)
                found.Add(l.Clone());
        }
        return found;
    }

    static string LayerIdOf(JsonElement layer)
        => layer.GetProperty("id").GetString() ?? "";

    /// <summary>作业状态写入（写操作记录 + 播 uisplit 事件）。</summary>
    UiSplitSnapshot Mutate(string screenId, string jobId, Func<UiSplitJob, bool> mutate,
        string actor, string op, string? elementId = null, string note = "")
        => MutateCore(screenId, jobId, mutate, job => job.Log.Add(new UiSplitLogEntry
        {
            At = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Actor = actor,
            Op = op,
            ElementId = elementId,
            Note = note,
        }), announce: true);

    /// <summary>静默写（工作底图备份刷新）：不写操作记录、不播事件——笔刷每一笔都会走到这里，不能刷日志与 SSE。</summary>
    UiSplitSnapshot MutateSilently(string screenId, string jobId, Func<UiSplitJob, bool> mutate)
        => MutateCore(screenId, jobId, mutate, onChanged: null, announce: false);

    /// <summary>读→改→CAS 保存的唯一实现。mutate 返回 false = 无需改，原样返回当前快照。</summary>
    UiSplitSnapshot MutateCore(string screenId, string jobId, Func<UiSplitJob, bool> mutate,
        Action<UiSplitJob>? onChanged, bool announce)
    {
        for (var attempt = 0; attempt < MaxCasRetries; attempt++)
        {
            var row = _store.GetUiSplitJob(screenId, jobId)
                ?? throw new InvalidOperationException($"拆 UI 作业不存在: '{jobId}'。{JobsHint(_store.ListUiSplitJobs(screenId))}");
            var job = row.ToJob();
            job.UpdatedAt = DateTime.UtcNow;
            if (!mutate(job))
                return UiSplitSnapshot.Of(row);
            onChanged?.Invoke(job);
            if (_store.TrySaveUiSplitJob(UiSplitJobRows.FromJob(job, row.Revision), row.Revision))
            {
                if (announce) _events?.Publish("uisplit", null, job.ScreenId, taskId: job.JobId);
                return new UiSplitSnapshot { Job = job, Revision = row.Revision + 1 };
            }
            Thread.Sleep(20); // 撞版本：重读重试（跨进程 CAS）
        }
        throw new InvalidOperationException(
            $"拆 UI 作业 {jobId} 连续 {MaxCasRetries} 次撞版本保存失败（并发修改激烈），稍后重试");
    }

    static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static double? Num(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    internal static UiSplitBbox? ReadBbox(JsonElement el)
    {
        if (!el.TryGetProperty("bbox", out var b) || b.ValueKind != JsonValueKind.Object) return null;
        var x = Num(b, "x");
        var y = Num(b, "y");
        var w = Num(b, "w");
        var h = Num(b, "h");
        if (x == null || y == null || w == null || h == null) return null;
        return UiSplitBbox.From((int)Math.Round(x.Value), (int)Math.Round(y.Value),
            Math.Max(1, (int)Math.Round(w.Value)), Math.Max(1, (int)Math.Round(h.Value)));
    }

    /// <summary>bbox 的正确形状（错误句里原样说给 agent 听）。</summary>
    public const string BboxShapeHint = "要的是对象 {\"x\":0,\"y\":0,\"w\":1920,\"h\":90}（左上角 x/y + 宽高 w/h，画布像素）";

    /// <summary>
    /// 取元素的 bbox；缺失或形状不对即抛出。错误句说清收到了什么、要什么（判定与措辞单源，所有调用点共用）。
    /// who 是句首主语（如「elements 里「顶部导航栏」」「新增元素「X」」），后面接 BboxProblem 的句子。
    /// </summary>
    public static UiSplitBbox ReadBboxOrThrow(JsonElement el, string who)
        => BboxProblem(el) is null && ReadBbox(el) is { } box
            ? box
            : throw new InvalidOperationException(who + (BboxProblem(el) ?? "的 bbox 无效"));

    /// <summary>plan 的元素字段（add / update 各一份，单源：校验与工具说明共用）。bbox 只认 x/y/w/h，update 另支持 move（BoxTransform，与 bbox 互斥）。</summary>
    public static readonly string[] PlanAddFields = { "name", "category", "bbox", "z", "shape", "text", "role", "group" };
    public static readonly string[] PlanUpdateFields = { "id", "name", "category", "bbox", "move", "z", "shape", "text", "role", "group" };
    static readonly string[] BoxTransformFields =
    {
        "up", "down", "left", "right", "dx", "dy",
        "w", "h", "dw", "dh",
        "anchor", "align", "relativeTo", "margin", "clamp",
    };

    /// <summary>解析语义化几何变换 move（BoxTransform）：必须为对象且字段全部合法，不静默忽略未知键。allowIdField=true 时允许同级带 id（供 ui_split_layout ops.move 复用，§18 单源）。</summary>
    internal static BoxTransform ReadBoxTransformOrThrow(JsonElement moveEl, string who, bool allowIdField = false)
    {
        if (moveEl.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{who} 的 move 必须是对象（BoxTransform），收到{KindName(moveEl)}");
        var extra = moveEl.EnumerateObject()
            .Select(p => p.Name)
            .Where(n => (!allowIdField || !string.Equals(n, "id", StringComparison.Ordinal)) && !BoxTransformFields.Contains(n))
            .ToList();
        if (extra.Count > 0)
            throw new InvalidOperationException(
                $"{who} 的 move 有不认识的字段 {string.Join("、", extra.Select(n => $"\"{n}\""))}。move 字段只认：{string.Join("、", BoxTransformFields)}");
        try
        {
            return JsonSerializer.Deserialize<BoxTransform>(moveEl.GetRawText(), MossLayoutDoc.JsonOpts)
                ?? throw new InvalidOperationException($"{who} 的 move 反序列化为空");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{who} 的 move 参数格式不合法：{ex.Message}", ex);
        }
    }

    /// <summary>元素对象的字段不在认识的列表里 = 明确报错（不静默忽略）。</summary>
    static void RequireKnownFields(JsonElement item, string[] known, string where)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{where} 必须是对象（元素），收到{KindName(item)}");
        var extra = item.EnumerateObject().Select(p => p.Name).Where(n => !known.Contains(n)).ToList();
        if (extra.Count > 0)
            throw new InvalidOperationException(
                $"{where} 有不认识的字段 {string.Join("、", extra.Select(n => $"\"{n}\""))}。元素字段只认：{string.Join("、", known)}");
    }

    /// <summary>元素名必填（缺失或空白 = 报错，不再默认「未命名元素」）。</summary>
    static string RequireName(JsonElement item, string where)
    {
        var n = Str(item, "name");
        if (string.IsNullOrWhiteSpace(n))
            throw new InvalidOperationException($"{where} 缺 name（元素名，必填且不能为空，如「金币图标」）");
        return n;
    }

    /// <summary>bbox 不合法的原因句（从「缺 bbox」或「的 bbox 格式不对」起）；合法时返回 null。</summary>
    public static string? BboxProblem(JsonElement el)
    {
        if (!el.TryGetProperty("bbox", out var b))
            return "缺 bbox（x/y/w/h，画布像素、左上原点）";
        var raw = Trunc(b.GetRawText(), 80);
        var got = b.ValueKind == JsonValueKind.Null ? "收到 null" : $"收到{KindName(b)} {raw}";
        if (b.ValueKind != JsonValueKind.Object)
            return $"的 bbox 格式不对：{got}，{BboxShapeHint}";
        var bad = new List<string>();
        foreach (var f in new[] { "x", "y", "w", "h" })
        {
            if (!b.TryGetProperty(f, out var v)) bad.Add($"缺字段 {f}");
            else if (v.ValueKind != JsonValueKind.Number) bad.Add($"字段 {f} 不是数字（收到{KindName(v)} {Trunc(v.GetRawText(), 40)}）");
        }
        if (bad.Count > 0) return $"的 bbox 字段不全或类型不对：{string.Join("；", bad)}。{got}，{BboxShapeHint}";
        // 多出来的键：不静默丢弃。元素字段（z/shape/name…）写进 bbox 时直接指路到元素上。
        var extra = b.EnumerateObject().Select(p => p.Name).Where(n => n is not ("x" or "y" or "w" or "h")).ToList();
        if (extra.Count == 0) return null;
        var notes = extra.Select(n => PlanAddFields.Contains(n)
            ? $"\"{n}\" 是元素字段，写在元素上（和 bbox 同级）"
            : $"\"{n}\" 不认识");
        return $"的 bbox 里只能有 x/y/w/h；{string.Join("；", notes)}";
    }

    static string KindName(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Array => "数组",
        JsonValueKind.Object => "对象",
        JsonValueKind.String => "字符串",
        JsonValueKind.Number => "数字",
        JsonValueKind.True or JsonValueKind.False => "布尔",
        _ => "null",
    };

    static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
