using System;
using System.Collections.Generic;
using System.Text.Json;
using SpritePipeline.Core.Store;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 拆 UI 作业的正文模型（一行一个任务，正文 JSON 文档存 <c>ui_split_jobs</c> 表）。
///
/// 设计口径（执行计划 §1/§3）：
/// - **生成任务的状态不重复存**：元素只记它发起过哪些任务号，查询时去 tasks 表取真实状态；
/// - **进行中不落库**：元素状态只有 todo / done / abandoned，"进行中"由最近一次尝试的任务状态派生；
/// - **bbox 一律原图像素**，左上角原点；
/// - 写入全部经 <see cref="UiSplitService"/>（读→改→CAS 保存），revision 不暴露给 agent。
///
/// ui-split 身份（老仓库 projectId/canvasId/nodeId 三元收敛）：作业绑定一个 screen 的一版
/// （ScreenId + SourceVersionKey）。
/// </summary>
public sealed class UiSplitJob
{
    public string JobId { get; set; } = "";
    /// <summary>作业归属的 screen id（资产归档、任务记录、SSE 定位都用它）。</summary>
    public string ScreenId { get; set; } = "";
    /// <summary>
    /// 作业所在版本的草稿键 versionKey（开工时当前版本的身份，= 版本代表图 variantId）。
    /// 作业的全部步骤都记在这份草稿的操作栈里；切指针 = 换了一份草稿 = 看不到这个作业。
    /// </summary>
    public string SourceVersionKey { get; set; } = "";
    /// <summary>开工时记下的底图层 id：抠图落层、去字换底都以它为目标（不随后续图层变动漂移）。草稿里工作底图被放回时会随之更新。</summary>
    public string BaseLayerId { get; set; } = "";
    /// <summary>
    /// 工作底图的后台备份（藏在图层列表之外）：工作底图层的 JSON 原文。活着的作业（running / stopped）每次草稿写入后随工作底图刷新，
    /// 只在内容或位置变了才写；草稿里工作底图丢了（被删 / 被撤销）就从这里自动放回（<see cref="UiSplitService"/>）。
    /// 收工 / 丢弃时清空。老作业缺字段 = null（开工或首次写入时从草稿补种）。
    /// </summary>
    public string? WorkingBaseBackupJson { get; set; }
    /// <summary>工作底图备份在图层数组里的下标（放回时的目标位置）。</summary>
    public int WorkingBaseBackupIndex { get; set; }
    /// <summary>最近一次自动放回工作底图的时刻（UTC "O"）；面板据此显示一次性通知。空 = 没发生过。</summary>
    public string WorkingBaseRestoredAt { get; set; } = "";
    /// <summary>收工或停止时保存出的新版本 variantId；草稿无任何改动则为空（没产生版本）。</summary>
    public string CommittedVariantId { get; set; } = "";
    /// <summary>running / done / stopped / discarded（草稿被丢弃，作业随之作废，不保存、不出版本）。</summary>
    public string Status { get; set; } = "running";
    /// <summary>
    /// agent 声明已完成的人工步骤（plan 的 stageDone）：omission_check / align / layering。
    /// 只记录，不做质量判断；顺序跳步不拒绝。老作业缺字段为空。
    /// </summary>
    public List<string> StagesDeclared { get; set; } = new();
    /// <summary>起点：existing=已有图 | generated=先按 bbox 生成再拆。</summary>
    public string RouteStart { get; set; } = "existing";
    /// <summary>开工时确认的扣费口径（用户原话或摘要）。</summary>
    public string CostConfirmation { get; set; } = "";
    /// <summary>
    /// 从头来时用户同意丢弃草稿的原话（仅 restart 开的作业有；与 CostConfirmation 同口径落在作业记录里，便于追溯）。
    /// 没有从头来的作业为空。
    /// </summary>
    public string RestartConfirmation { get; set; } = "";
    /// <summary>坐标基准：原图（source）变体。</summary>
    public string SourceVariantId { get; set; } = "";
    public int SourceW { get; set; }
    public int SourceH { get; set; }
    public List<UiSplitElement> Elements { get; set; } = new();
    /// <summary>
    /// 作业级尝试：不挂在某个元素上的提交（bbox 局部编辑、整体提取）。与元素尝试同形，
    /// 同样带 TaskId，状态从 tasks 表现取；采用时按 taskId 在这里（及元素尝试里）找回。
    /// </summary>
    public List<UiSplitAttempt> JobAttempts { get; set; } = new();
    /// <summary>
    /// 智能重建记录（重抠已采用元素、且它上方压着已采用元素时）：按移除链逐个移除得到重建画面，再抠目标元素。
    /// 状态正文落作业，推进由任务终态回调驱动（<see cref="UiSplitService"/> 的 AdvanceRebuild），不做轮询。
    /// </summary>
    public List<UiSplitRebuild> Rebuilds { get; set; } = new();
    /// <summary>泛洪切分（SplitSheet）落下的组件清单，直接采用组件切片前据此校验 agent 已看过。</summary>
    public List<UiSplitComponentRecord> Components { get; set; } = new();
    public List<UiSplitLogEntry> Log { get; set; } = new();
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // —— 派生 ——（不落库，查询时由 service 现算）

    public const string StatusRunning = "running";
    public const string StatusDone = "done";
    public const string StatusStopped = "stopped";
    public const string StatusDiscarded = "discarded";
    public const string StateTodo = "todo";
    public const string StateDone = "done";
    public const string StateAbandoned = "abandoned";
}

public sealed class UiSplitElement
{
    /// <summary>元素 id（e01、e02…，作业内唯一）。</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>text|ui|icon|panel|character|avatar|progress|art_text|dynamic_text|dynamic_number|other。</summary>
    public string Category { get; set; } = "other";
    public UiSplitBbox Bbox { get; set; } = new();
    /// <summary>
    /// 文字类元素（text/dynamic_text/dynamic_number/art_text）的逐字原文（多行用 \n）。
    /// 文字类元素必填；抠图提示词必须逐字包含它的每一行（CutoutPromptRules）。非文字类元素可为空。
    /// </summary>
    public string? Text { get; set; }
    /// <summary>
    /// 形状：rect=方框（缺省）| ellipse=圆形（bbox 内切椭圆）。决定抠图/修补的遮罩形状与采用时的贴回范围；
    /// 相交、遮挡等几何判断一律仍按 bbox 矩形。老作业缺字段 = rect。
    /// </summary>
    public string Shape { get; set; } = BboxMask.ShapeRect;

    /// <summary>
    /// **这件要取哪一部分**（2026-11-26 加）。`Category` 说的是"这是什么"，
    /// `Role` 说的是"我要从中取哪块"——同一个按钮可以取底板、取图标、取文字，靠它区分。
    ///
    /// - `glyph`：按钮/面板上的**字形**。只保留字形本身与它自带的描边/发光/渐变，剔除底板、图标、相邻元素。
    /// - `icon`：按钮/面板上的**图标**。只保留图标形状，剔除底板、文字、底座光晕。
    /// - `plate`：**底板/面板本体**（含边框、装饰线）。剔除压在它上面的图标与文字。
    /// - `control`：**整块控件**（底板+图标+文字一起，不拆时用）。
    /// - `subject`：角色/头像/立绘等**主体整体**。
    ///
    /// 空 = 按 `Category` 推断（见 <see cref="UiSplitRoles"/>）。老作业缺字段 = 空。
    /// </summary>
    public string Role { get; set; } = "";

    /// <summary>
    /// **拆分来源组**（2026-11-26 加）：同一个按钮/面板拆出来的几件（底板、图标、文字）共用一个组名。
    /// 作用：**组内 bbox 允许重叠**（它们本来就是同一块区域的不同部分），跨组仍按原规则拒绝重叠。
    /// 空 = 不参与分组，按普通元素处理。
    /// </summary>
    public string Group { get; set; } = "";

    /// <summary>层级，越大越靠上。</summary>
    public int Z { get; set; }
    /// <summary>todo / done / abandoned（"进行中"由最近一次尝试的任务状态派生，不存）。</summary>
    public string State { get; set; } = UiSplitJob.StateTodo;
    /// <summary>每次尝试一条，留痕可回看。</summary>
    public List<UiSplitAttempt> Attempts { get; set; } = new();
    /// <summary>采用了哪一次、落成了哪个图层。</summary>
    public UiSplitAccept? Accepted { get; set; }
    public string? AbandonReason { get; set; }

    /// <summary>最近一次尝试（没有则 null）。</summary>
    public UiSplitAttempt? LastAttempt => Attempts.Count == 0 ? null : Attempts[^1];
}

public sealed class UiSplitBbox
{
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }

    public static UiSplitBbox From(int x, int y, int w, int h) => new() { X = x, Y = y, W = w, H = h };
}

/// <summary>一次尝试。op 决定产物怎么被采用（见 UiSplitService.Apply）。</summary>
public sealed class UiSplitAttempt
{
    public int Seq { get; set; }
    /// <summary>extract=移除拆图 | edit=局部编辑 | component=整体提取切出的组件 | whole=整体提取整图。</summary>
    public string Op { get; set; } = "extract";
    /// <summary>关联的生成任务号（op=component 时为空，产物直接给 variantId）。</summary>
    public string TaskId { get; set; } = "";
    /// <summary>op=component 时产物直接是这个变体（无需查任务）。</summary>
    public string? VariantId { get; set; }
    /// <summary>发起这次尝试时用的底图变体（回看当时从哪剥的）。</summary>
    public string? SourceVariantId { get; set; }
    /// <summary>产物覆盖的矩形（原图像素）。edit/whole 登记的范围；空 = 未定，采用时按任务回执算（整图）。</summary>
    public UiSplitBbox? Rect { get; set; }
    /// <summary>遮罩形状（op=edit 时登记；rect | ellipse）。采用 bbox 级编辑时据此把贴回限在椭圆内。</summary>
    public string Shape { get; set; } = BboxMask.ShapeRect;
    /// <summary>
    /// op=extract 时：提交抠图那一刻送进工作流的遮罩外扩像素（元素框外扩）。采用贴回按它算遮罩形状，与送进去的遮罩同口径。
    /// 老作业缺字段 = null（采用时如实报错，不拿现配置凑数）。
    /// </summary>
    public int? MaskGrowPx { get; set; }
    /// <summary>
    /// op=extract 时：提交那一刻元素的框（抠图、移除都是按它切的）。之后元素的框/形状再改，这次尝试的产物就是按旧框切的——
    /// 由 <see cref="UiSplitService.StaleReason"/> 现算判为「已失效」（派生，不存失效标记），不许采用、已采用的也不许收工，必须重抠。
    /// 老作业缺字段 = null：无从判定，不判失效（如实不猜）。
    /// </summary>
    public UiSplitBbox? FrameAtSubmit { get; set; }
    /// <summary>op=extract 时：提交那一刻元素的形状（rect | ellipse），与 <see cref="FrameAtSubmit"/> 同口径；老作业 null。</summary>
    public string? ShapeAtSubmit { get; set; }
    /// <summary>op=extract 时本次调用覆盖的移除链蒙版外扩系数；null = 保留工作流模板值。</summary>
    public double? RemoveCropExpand { get; set; }
    /// <summary>op=extract 时本次调用覆盖的抠图链蒙版外扩系数；null = 保留工作流模板值。</summary>
    public double? CutoutCropExpand { get; set; }
    /// <summary>已作为底图采用过（同一结果不许再采一次，防止旧结果回贴覆盖后来的编辑）。</summary>
    public bool Adopted { get; set; }
    /// <summary>
    /// 被用户在「待审」里驳回（人的审批动作，经 HTTP 路由）：这次结果不再是「待判断」，也不许再被采用；
    /// 元素本身仍是待做，等 agent 重抠。老作业缺字段 = false。
    /// </summary>
    public bool Rejected { get; set; }
    /// <summary>
    /// agent 看过这次结果的时刻（ui_split_view mode=compare 展示的正是它的抠图产物）。采用前由 agent 侧强验证要求非空，
    /// 只认本次尝试自己的记录，别的尝试的查看不顶替。人手编辑器路径不读它。
    /// </summary>
    public string? ViewedAt { get; set; }
    public string At { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>
/// 整体提取切出的一个组件（SplitSheet 落下，供 agent 直接采用时校验「看过」）。
/// VariantId = 组件的资产变体；Bounds = 组件在整张切图上的框（看图时按框对位）；ViewedAt = agent 在 mode=components 看过它的时刻。
/// </summary>
public sealed class UiSplitComponentRecord
{
    public string SheetVariantId { get; set; } = "";
    public int Index { get; set; }
    public string VariantId { get; set; } = "";
    public UiSplitBbox Bounds { get; set; } = new();
    public string? ViewedAt { get; set; }
}

/// <summary>
/// 采用记录。元素↔图层的对应只认名字（图层名 = 元素名，见 <see cref="UiSplitService"/>），记录里不存图层 id：
/// 图层 id 会在图层删除后被新层复用，存了就会指到别人的层。
/// </summary>
public sealed class UiSplitAccept
{
    public int Seq { get; set; }
    /// <summary>采用时实际覆盖的矩形（原图像素）——同批冲突判定的依据。</summary>
    public UiSplitBbox? Rect { get; set; }
    /// <summary>采用时刻（UTC，"O" 格式，字符串可直接比较先后）。老作业无此字段为空。</summary>
    public string At { get; set; } = "";
    /// <summary>
    /// 采用前的底图变体（快照）：重抠/自动避让时，贴回范围内恢复到这张。老作业无此字段为 null，
    /// 由 <see cref="UiSplitService"/> 按采用顺序推出，推不出则如实报错。
    /// </summary>
    public string? BeforeBackgroundVariantId { get; set; }
    /// <summary>本元素采用产出的底图（重抠采用只换图层，不更新它）；智能重建据 Before≠After 判定它改过哪些像素。组件切片不贴回，为 null。</summary>
    public string? AfterBackgroundVariantId { get; set; }
    /// <summary>
    /// 本元素的抠图产物变体 + 落位框（2026-11-30 领域保护用）：alpha &gt; 阈值的像素 = 本元素的精确领域，
    /// 别的元素采纳贴回时领域内一律恢复为本元素采用后的底图快照——残留清除与采纳顺序无关。
    /// 老作业缺字段 = null（领域退化为 Before/After 差分域）。组件切片不贴回，为 null。
    /// </summary>
    public string? CutoutVariantId { get; set; }
    public UiSplitBbox? LayerBox { get; set; }
    /// <summary>上次采纳写回工作底图时使用的移除外扩框（RemoveMask）；回滚重抠时用于把 UndoPatch 扫描窗精准收窄到该框（含 1..3 级羽化尾）。</summary>
    public UiSplitBbox? RemoveBox { get; set; }
}

public sealed class UiSplitLogEntry
{
    public string At { get; set; } = "";
    /// <summary>agent:builtin | agent:mcp | user。</summary>
    public string Actor { get; set; } = "";
    public string Op { get; set; } = "";
    public string? ElementId { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>
/// 一次智能重建（用户原话 2026-11-16：「素材应该从原图上取」「把下面的按钮也体现出来」）。
/// 目标元素 x 上方压着已采用元素（移除链）时：先按链顺序逐个移除（各自的移除结果只进重建画面、不进待审、不改底图），
/// 得到重建画面，再对 x 提交一次抠图（输入 = 重建画面）。x 的采用由 agent 另行决定，本记录只管重建过程。
/// Status：running（移除链进行中）| submitted（x 的抠图已提交，结果进 x 的尝试）| failed（某一步失败，x 不提交）。
/// </summary>
public sealed class UiSplitRebuild
{
    public const string StatusRunning = "running";
    public const string StatusSubmitted = "submitted";
    public const string StatusFailed = "failed";

    public string Id { get; set; } = "";
    /// <summary>目标元素 x（重建完要抠的那个）。</summary>
    public string ElementId { get; set; } = "";
    /// <summary>x 的抠图提示词（抠图段，同 extract 的 prompt）。</summary>
    public string CutoutPrompt { get; set; } = "";
    /// <summary>x 的移除提示词（空 = 纯移除）。</summary>
    public string? RemovePrompt { get; set; }
    public double? RemoveCropExpand { get; set; }
    public double? CutoutCropExpand { get; set; }
    /// <summary>提交时的遮罩外扩像素（x 的抠图按它算遮罩，同 attempt.MaskGrowPx）。</summary>
    public int MaskGrowPx { get; set; }
    /// <summary>当前重建画面的变体（每一步移除后刷新）。</summary>
    public string CanvasVariantId { get; set; } = "";
    /// <summary>移除链，按执行顺序（Z 降序、同 Z 按采用时刻）。</summary>
    public List<UiSplitRebuildStep> Steps { get; set; } = new();
    public string Status { get; set; } = "running";
    /// <summary>失败原文（Status=failed 时）。</summary>
    public string? Error { get; set; }
    /// <summary>x 的抠图任务号（Status=submitted 时；同时挂在 x 的尝试上）。</summary>
    public string? TaskId { get; set; }
    /// <summary>发起时刻（UTC "O"）。</summary>
    public string At { get; set; } = "";
}

/// <summary>智能重建的一步：移除链上的一个已采用元素（只用于重建画面，不进待审）。</summary>
public sealed class UiSplitRebuildStep
{
    public string ElementId { get; set; } = "";
    /// <summary>这一步的移除提示词（空 = 纯移除）。</summary>
    public string? RemovePrompt { get; set; }
    /// <summary>这一步送进工作流的画面变体（推进时用它算三方比较）。</summary>
    public string? InputVariantId { get; set; }
    /// <summary>这一步的编辑任务号（pending 时为空）。</summary>
    public string? TaskId { get; set; }
    /// <summary>pending | running | done | failed。</summary>
    public string Status { get; set; } = "pending";
}

/// <summary>
/// 作业正文与存储行（<see cref="Store.UiSplitJobRow"/>，列形状归 IStudioStore）之间的换装。
/// 正文（列外冗余）：CAS 后的最新 revision 由存储层回填，模型本身不持有。
/// </summary>
public static class UiSplitJobRows
{
    public static UiSplitJobRow FromJob(UiSplitJob job, long revision)
        => FromJson(job, JsonSerializer.Serialize(job, UiSplitJson.Opts), revision);

    /// <summary>正文原文直接落行（工程恢复写入原文，不经模型再序列化）；job 只取列字段。</summary>
    public static UiSplitJobRow FromJson(UiSplitJob job, string json, long revision)
        => new()
        {
            JobId = job.JobId,
            ScreenId = job.ScreenId,
            VersionKey = job.SourceVersionKey,
            Status = job.Status,
            Revision = revision,
            Json = json,
            CreatedAt = job.CreatedAt.ToString("O"),
            UpdatedAt = job.UpdatedAt.ToString("O"),
        };

    public static UiSplitJob ToJob(this UiSplitJobRow row)
        => JsonSerializer.Deserialize<UiSplitJob>(row.Json, UiSplitJson.Opts)
           ?? throw new InvalidOperationException($"拆 UI 作业正文损坏: {row.JobId}");
}

/// <summary>作业正文 JSON 序列化口径（camelCase；存储层不解释内容）。</summary>
public static class UiSplitJson
{
    public static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>作业携带 revision 的快照（service 内部读→改→CAS 用；agent 永远看不到 revision）。</summary>
public sealed class UiSplitSnapshot
{
    public UiSplitJob Job { get; init; } = new();
    public long Revision { get; init; }

    public static UiSplitSnapshot Of(UiSplitJobRow row) => new() { Job = row.ToJob(), Revision = row.Revision };
}
