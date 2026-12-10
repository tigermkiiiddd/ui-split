using System.Collections.Generic;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Tasks;
namespace SpritePipeline.Core.Store;

/// <summary>
/// ui-split 的小数据统一持久化接口:screen / 版本 / 生成任务记录 / 变体登记 / 拆 UI 作业 / 版本草稿。
/// Core 零依赖——只定义接口,实现(SQLite)在 ui-split/server/Db/StudioDb.Store.cs（StudioDb partial）。
/// 实现方把 db 当带事务的文档库用:文档列(tasks.json / job json / draft json)存 JSON 字符串。
/// 与老仓库 IPipelineStore 的差异:projectId/canvasId 二元组收敛成 screenId 一元;
/// 进程租约不进接口（ui-split 单进程，恢复直接续跑，见 TaskRegistry.Restore）。
/// </summary>
public interface IStudioStore
{
    // ---- 生成任务记录(每一次生成请求都有可查证的历史) ----

    /// <summary>
    /// 原子分配下一个任务序号（task_&lt;序号&gt; 的序号部分）。实现必须保证跨并发调用永不返回重复值，
    /// 且不受进程启停影响（序号只增不减，历史记录不重排）。
    /// </summary>
    long AllocateTaskSequence();
    /// <summary>把任务序号推进到至少 <paramref name="issued"/>（恢复/导入带入的 task_&lt;n&gt; 已占用 n，之后的分配必须越过它）。只增不减。</summary>
    void AdvanceTaskSequenceTo(long issued);
    /// <summary>新建一条任务记录；taskId 已存在抛 <see cref="TaskIdConflictException"/>，不覆盖既有记录。</summary>
    void CreateTask(GenerateRecord r);
    /// <summary>更新一条已存在的记录(按 taskId 定位,整覆写)。新建走 CreateTask。</summary>
    void SaveTask(GenerateRecord r);
    /// <summary>恢复全部记录。</summary>
    List<GenerateRecord> LoadAllTasks();

    // ---- 变体登记(资产索引;字节在 AssetStore 管的 assets 文件夹) ----

    void SaveVariant(VariantEntry v);
    VariantEntry? GetVariant(string variantId);
    /// <summary>列一个 screen 的变体索引(新→旧)。</summary>
    List<VariantEntry> ListVariants(string screenId);
    /// <summary>
    /// 删掉变体索引行（返回被删的 rel_path 列表，物理文件由调用方按资产根删除）。
    /// 用于任务中途失败/取消后半份产物的回收——这些产物既不被任何记录引用，也无人清理。
    /// </summary>
    List<string> DeleteVariants(IReadOnlyList<string> variantIds);

    // ---- 资产序号（(screenId, prefix) 域内递增;序号只增不减） ----

    /// <summary>按(screenId, prefix)事务递增正式资产序号。Prefix 由 AssetStore 从 screenId 派生。</summary>
    AssetSequenceAllocation AllocateAssetSequence(string screenId, string prefix);

    // ---- screen（界面卡片；正文 JSON 列宽表，形状由消费端定） ----
    //
    // 本地单用户版（2026-12-10 拆除登录/租户维度）：无归属维度，screenId 是聚合根，
    // 其下的版本/变体/作业/草稿都随它归属；HTTP 路由与 Core 服务共用同一组方法。

    List<ScreenRow> ListScreens();
    /// <summary>按 id 取一条;不存在返回 null。</summary>
    ScreenRow? GetScreen(string screenId);
    ScreenRow CreateScreen(string screenId, string name, string now);
    /// <summary>删界面及附属（版本行）；变体行是否清理由调用方决定。返回是否命中。</summary>
    bool DeleteScreen(string screenId);
    /// <summary>写版面 JSON（agent 画的 JSON bbox 节点）。返回是否命中。</summary>
    bool SetScreenLayout(string screenId, string? layoutJson, string now);
    /// <summary>读界面的生图簿记（screens.gen_* 列，不在版面 JSON 里）；界面不存在 = null。</summary>
    ScreenGenerateState? GetScreenGenerateState(string screenId);
    /// <summary>写界面的生图簿记。返回是否命中。</summary>
    bool SetScreenGenerateState(string screenId, ScreenGenerateState state);
    /// <summary>记当前指针版本。返回是否命中。</summary>
    bool SetCurrentVersion(string screenId, string versionKey, string now);

    // ---- screen 版本 ----

    void SaveVersion(VersionRow row);
    /// <summary>列一个 screen 的全部版本（按 created_at 升序）。</summary>
    List<VersionRow> ListVersions(string screenId);
    VersionRow? GetVersion(string screenId, string versionKey);

    // ---- 拆 UI 作业（一屏一单；正文 JSON 文档 + revision 跨写 CAS，写法照抄老仓库视频表） ----

    /// <summary>按 id 取一条拆 UI 作业；不存在返回 null。</summary>
    UiSplitJobRow? GetUiSplitJob(string screenId, string jobId);
    /// <summary>列一个 screen 的拆 UI 作业，新→旧；可选限定版本草稿键（versionKey 给了 = 只列那一版上的作业）。</summary>
    List<UiSplitJobRow> ListUiSplitJobs(string screenId, string? versionKey = null);
    /// <summary>
    /// 以 expectedRevision 做跨写 CAS 保存拆 UI 作业。expectedRevision=0 = 新建（insert-only，
    /// 同号已存在返回 false）；否则 UPDATE ... WHERE revision=expected，0 行更新 = 撞版本返回 false。
    /// 成功后行的 revision 必须为 expectedRevision+1。行键取 row 的 (ScreenId, JobId)。
    /// </summary>
    bool TrySaveUiSplitJob(UiSplitJobRow row, long expectedRevision);

    // ---- 版本草稿（每版至多一份；正文 JSON + revision CAS）。操作栈不在这里（只在后端内存） ----

    /// <summary>按草稿键取一份草稿；不存在返回 null。</summary>
    LayerDraftRow? GetLayerDraft(string screenId, string versionKey);
    /// <summary>列一个 screen 下全部版本的草稿（按 versionKey 升序）。</summary>
    List<LayerDraftRow> ListLayerDrafts(string screenId);
    /// <summary>
    /// 以 expectedRevision 做跨写 CAS 保存草稿。expectedRevision=0 = 新建（insert-only，同键已存在返回 false）；
    /// 否则 UPDATE ... WHERE revision=expected，0 行更新 = 撞版本返回 false。
    /// 成功后行的 revision 必须为 expectedRevision+1。
    /// </summary>
    bool TrySaveLayerDraft(LayerDraftRow draft, long expectedRevision);
    /// <summary>删草稿；返回是否真删到了一行（会话状态随行一并删除）。</summary>
    bool DeleteLayerDraft(string screenId, string versionKey);

    // ---- Agent 会话（内置拆层 agent 的对话；两轨：展示卡 Messages + LLM 保真日志 LlmLog，均 append-only）----

    /// <summary>新建会话（insert-only；同号已存在抛异常）。</summary>
    void CreateAgentSession(Agent.AgentSessionRow row);
    /// <summary>列会话（updated_at 新→旧）；screenId 给了只列该界面的。</summary>
    List<Agent.AgentSessionRow> ListAgentSessions(string? screenId);
    /// <summary>按 id 取会话；不存在返回 null。</summary>
    Agent.AgentSessionRow? GetAgentSessionRow(string sessionId);
    /// <summary>会话号是否已被占用：工程导入用它区分「已存在的会话」。</summary>
    bool AgentSessionIdTaken(string sessionId);
    /// <summary>删除会话及其两轨日志；返回是否命中。</summary>
    bool DeleteAgentSession(string sessionId);
    /// <summary>刷新会话 updated_at（追加消息/日志后调用方也可不显式调：Append 类自带触碰）。</summary>
    void TouchAgentSession(string sessionId, long nowUnixSeconds);

    /// <summary>追加一条展示卡（seq 自动递增；并触碰会话 updated_at）。</summary>
    void AppendAgentMessage(string sessionId, Agent.AgentChatMessage message);
    /// <summary>
    /// 读展示轨：since/lastId = 前端缓存游标（已有条数 + 末条 id）。对得上返回增量（Reset=false，只含 since 之后的新条），
    /// 对不上/缺参返回全量（Reset=true）。Total 恒为当前总数。
    /// </summary>
    Agent.AgentSessionMessagesPage ListAgentMessages(string sessionId, int? since, string? lastId);

    /// <summary>追加一条 LLM 保真日志（seq 自动递增；append-only，不改既有条目）。</summary>
    void AppendAgentLlm(string sessionId, Agent.AgentLlmMessage entry);
    /// <summary>整份 LLM 日志（seq 升序；模型回放轨，永不进 HTTP 出口）。</summary>
    List<Agent.AgentLlmMessage> ListAgentLlm(string sessionId);

    /// <summary>成对截断两轨：展示轨保留前 keepMessages 条、LLM 轨保留前 keepLlm 条（rerun/edit 用）。</summary>
    void TruncateAgentSession(string sessionId, int keepMessages, int keepLlm);
}

/// <summary>
/// 界面的生图簿记（screens 的 gen_* 列）：不是版面，不进 layout_json。
/// TaskId = 等着落地的那次生图任务（终态落地后清空）；VariantId/VersionKey = 最近一次落地的产物与版本；
/// SubmittedJson = 最近一次提交给模型的草稿原文（留档）。
/// </summary>
public sealed record ScreenGenerateState(string? TaskId, string? VariantId, string? VersionKey, string? SubmittedJson)
{
    public static readonly ScreenGenerateState None = new(null, null, null, null);
}

/// <summary>screens 表一行（正文列存 JSON 字符串，形状由消费端解释）。</summary>
public sealed record ScreenRow(
    string ScreenId, string Name, string? CurrentVersionId, string? LayoutJson,
    string CreatedAt, string UpdatedAt);
/// <summary>screen_versions 表一行。LayerDoc = 该版图层文档原文（可空）。</summary>
public sealed record VersionRow(
    string ScreenId, string VersionKey, string VariantId, string? LayerDoc, int Width, int Height, string CreatedAt);

/// <summary>
/// 拆 UI 作业存储行：只定表列形状，作业正文（Json）的领域结构归 UiSplit 服务层解释——
/// 存储层不持有 UiSplitJob 文档类型，换正文形状不动库。
/// </summary>
public sealed class UiSplitJobRow
{
    public string JobId { get; set; } = "";
    public string ScreenId { get; set; } = "";
    public string VersionKey { get; set; } = "";
    public string Status { get; set; } = "";
    public long Revision { get; set; }
    /// <summary>作业正文 JSON（camelCase 文档）。</summary>
    public string Json { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>版本草稿存储行（layer_drafts 表列形状；正文 JSON 归草稿服务层解释）。</summary>
public sealed class LayerDraftRow
{
    public string ScreenId { get; set; } = "";
    public string VersionKey { get; set; } = "";
    public long Revision { get; set; }
    /// <summary>草稿正文 JSON（camelCase 文档；编辑器会话状态如需持久也并进这份文档，无独立列）。</summary>
    public string Json { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}
