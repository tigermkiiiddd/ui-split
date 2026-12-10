using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SpritePipeline.Core.Agent;
using SpritePipeline.Core.Canvases;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.Tasks;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Project;

/// <summary>
/// 工程文件（下载 / 导入）的唯一业务实现（AGENTS §18：同一动作只此一处）。
///
/// 工程文件 = 单个 zip（扩展名口径 <c>.uisp.zip</c>），内容是**现有持久化的超集导出**，不是另一套格式：
/// <list type="bullet">
/// <item><c>manifest.json</c> — 身份与元数据（schemaVersion / screenId / versionKey / name / 尺寸 / 时间）+ 资产索引；</item>
/// <item><c>layerdoc.json</c> — 图层文档原文（当前编辑态：有草稿取草稿文档，无草稿取版本层文档）；</item>
/// <item><c>session.json</c> — 草稿会话态（参考线 / 参考图叠图），没有则不写这个条目；</item>
/// <item><c>composite.png</c> — 版本代表图（新建版本时用它当 variantId 指向的字节）；</item>
/// <item><c>assets/NNNN.ext</c> — 文档与会话里引用到的全部资产字节（草稿像素块 + 已登记变体）。</item>
/// </list>
///
/// **引用不重写**：资产以它原本的身份恢复——草稿像素块按字节哈希回到 <c>draft-blob:&lt;hash&gt;</c>，
/// 变体按其 (screenId/contentId/taskId/variantIndex/ext) 原样登记回来，于是文档里的 url 原样可用。
/// 这也是导入校验的一条硬线：引用的变体必须属于 manifest.screenId，跨界面引用无法在同一身份下复原 = 明确拒收。
///
/// 版本恢复口径：screen/版本不存在就建（layer_doc = 导入文档，variantId = 工程里的代表图）；
/// 已存在则**不改版本行**（那是用户已保存的成果），把导入文档写进草稿（经 LayerDraftService.WriteDocNoStep，
/// 与既有草稿写入口同一实现），编辑器打开时看到的就是工程里的编辑态，hasChanges 如实反映与已保存版本的差异。
/// </summary>
public sealed class ProjectFileService
{
    const string Module = "ProjectFile";

    /// <summary>工程文件格式标识（manifest.format）。</summary>
    public const string Format = "ui-split-project";

    /// <summary>当前支持的 schema 版本。读到别的版本一律明确拒收，不做静默兼容。</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>图层里承载像素引用的字段（与 ScreenVersionSaver 同口径：普通层 url、智能层 sourceUrl、蒙版 maskUrl）。</summary>
    static readonly string[] PixelFields = { "url", "sourceUrl", "maskUrl" };

    static readonly JsonSerializerOptions DocWriteOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonSerializerOptions SessionsReadOpts = new() { PropertyNameCaseInsensitive = true };
    static readonly JsonSerializerOptions ManifestWriteOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    static readonly JsonSerializerOptions TaskJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    readonly IStudioStore _store;
    readonly AssetStore _assets;
    readonly LayerDraftService _drafts;
    readonly TaskRegistry _tasks;

    public ProjectFileService(IStudioStore store, AssetStore assets, LayerDraftService drafts, TaskRegistry tasks)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
    }

    // ---------------------------------------------------------------- 导出

    /// <summary>导出结果：zip 字节 + 文件名（下载头用）+ 清单（测试与日志读它，不再自己解析 zip）。</summary>
    public sealed record ExportResult(string FileName, byte[] ZipBytes, ProjectManifest Manifest);

    /// <summary>
    /// 打包一份工程。<paramref name="versionKey"/> 有值时必须是已存在的版本；为空时导出**无版本形态**
    /// （版面 + agent 会话，见文件头）——只允许用于尚无版本的界面，有版本的界面不许漏掉版本身份。
    /// </summary>
    /// <exception cref="ArgumentException">身份参数非法 / screen 或版本不存在（路由按 400/404 分类，见路由）。</exception>
    /// <exception cref="InvalidOperationException">引用解析不到字节、文档结构非法（如实报错，不产出半份工程）。</exception>
    public ExportResult Export(string screenId, string? versionKey)
    {
        var screen = _store.GetScreen(screenId)
                     ?? throw new ProjectFileRefusedException(404, $"界面不存在: '{screenId}'");
        BuildArgs args;
        if (string.IsNullOrWhiteSpace(versionKey))
        {
            if (screen.CurrentVersionId != null)
                throw new ProjectFileRefusedException(400, "缺少 versionKey（版本身份，见 screen 的 versions）");
            args = new BuildArgs(Screen: screen, Version: null, Width: 0, Height: 0, DocJson: null, SessionJson: null,
                Refs: Array.Empty<string>(), DraftHasChanges: false, Sessions: ExportSessions(screenId),
                Jobs: Array.Empty<UiSplitJobRow>(), Tasks: Array.Empty<GenerateRecord>());
        }
        else
        {
            var key = new LayerDraftKey(screenId, versionKey);
            var version = _store.GetVersion(screenId, versionKey)
                          ?? throw new ProjectFileRefusedException(404, $"该界面没有版本 {versionKey}");

            // 当前编辑态：有草稿用草稿文档（人正在改的状态），没有则 Open 按版本层文档/代表图建出种子。
            // Open 幂等且是草稿的唯一建入口，不能在这里另造一份种子（§18）。
            var draft = _drafts.Open(key);
            var docJson = draft.Doc;
            var sessionJson = _drafts.GetSession(key);
            var docNode = JsonNode.Parse(docJson) as JsonObject
                          ?? throw new InvalidOperationException("图层文档不是 JSON 对象");
            var width = ReadInt(docNode["canvas"] as JsonObject, "w") is { } w && w > 0 ? w : version.Width;
            var height = ReadInt(docNode["canvas"] as JsonObject, "h") is { } h && h > 0 ? h : version.Height;

            // 引用 → 字节：文档三字段 + 会话里的参考图。
            var refs = new List<string>();
            CollectDocRefs(docNode, refs);
            CollectSessionRefs(sessionJson, refs);
            // 拆 UI 作业：当前版本上的作业原文，作业引用的资产（extracted 结果等）一并进工程
            var jobRows = _store.ListUiSplitJobs(screenId, versionKey);
            refs.AddRange(JobAssetRefs(jobRows.Select(r => JsonNode.Parse(r.Json))));
            // 作业尝试引用的任务记录（提示词 / 产物）一并进工程，恢复后尝试面板才有提示词
            var taskRecords = TaskRecordsOf(jobRows);
            refs.AddRange(TaskAssetRefs(taskRecords));

            args = new BuildArgs(
                Screen: screen, Version: version, Width: width, Height: height,
                DocJson: docJson, SessionJson: sessionJson, Refs: refs,
                DraftHasChanges: _drafts.HasChanges(draft),
                Sessions: ExportSessions(screenId), Jobs: jobRows, Tasks: taskRecords);
        }

        var zipBytes = BuildZip(args);
        var manifest = ReadManifestFromZip(zipBytes)
                       ?? throw new InvalidOperationException("工程清单写入后立即读取失败（内部错误）");
        var fileName = FileNameOf(screen.Name, screenId);
        PipeLog.Info(Module,
            $"export screen={screenId} version={versionKey ?? "(none)"} assets={manifest.Assets.Count} " +
            $"sessions={manifest.SessionCount} bytes={zipBytes.Length} draftChanges={manifest.DraftHasChanges} " +
            $"compositeStale={manifest.CompositeStale}");
        return new ExportResult(fileName, zipBytes, manifest);
    }

    /// <summary>下载文件名：界面名净化 + 界面 id（名字重复时也能认出是谁的工程）。</summary>
    static string FileNameOf(string screenName, string screenId)
    {
        var safe = AssetStore.SanitizeFileName(screenName);
        if (safe.Length == 0) safe = "ui-split";
        return $"{safe}-{screenId}.uisp.zip";
    }

    /// <summary>Version / DocJson 为 null = 无版本形态（只有版面 + 会话）。</summary>
    sealed record BuildArgs(
        ScreenRow Screen, VersionRow? Version, int Width, int Height,
        string? DocJson, string? SessionJson, IReadOnlyList<string> Refs, bool DraftHasChanges,
        IReadOnlyList<ExportedSession> Sessions, IReadOnlyList<UiSplitJobRow> Jobs, IReadOnlyList<GenerateRecord> Tasks);

    /// <summary>一条待恢复的拆 UI 作业：正文（camelCase 原文）+ 解析出的作业文档（只取列字段与校验用）。</summary>
    sealed record ParsedJob(JsonObject Node, string Json, UiSplitJob Job);

    /// <summary>
    /// 作业正文里引用的资产：所有 *VariantId 字段（归属 / 尝试 / 底图 / 拆出的元素图），取规范形（裸 variantId）。
    /// 前端快照缓存键、check 报缺、manifest 资产索引都以此串为准。
    /// </summary>
    static List<string> JobAssetRefs(IEnumerable<JsonNode?> jobs)
    {
        var into = new List<string>();
        void Walk(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                foreach (var (name, child) in obj)
                {
                    if (name.EndsWith("VariantId", StringComparison.OrdinalIgnoreCase) && child is JsonValue v
                        && v.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                        into.Add(CanonicalRef(id));
                    else Walk(child);
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr) Walk(item);
            }
        }
        foreach (var job in jobs) Walk(job);
        return into.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>作业列表（原文）：工程 zip 的 jobs.json 与 GET /api/project-file/jobs 共用同一形状。</summary>
    static JsonArray JobsArray(IEnumerable<UiSplitJobRow> rows) =>
        new(rows.Select(r => (JsonNode?)JsonNode.Parse(r.Json)).ToArray());

    static byte[] SerializeJobs(IEnumerable<UiSplitJobRow> rows) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["jobs"] = JobsArray(rows) }.ToJsonString(DocWriteOpts));

    /// <summary>作业原文里出现的任务号（尝试 / 作业级尝试 / 重建 / 重建步骤的 taskId），去重保序。</summary>
    static List<string> JobTaskIds(IEnumerable<JsonNode?> jobs)
    {
        var into = new List<string>();
        void Walk(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                foreach (var (name, child) in obj)
                {
                    if (string.Equals(name, "taskId", StringComparison.OrdinalIgnoreCase) && child is JsonValue v
                        && v.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                        into.Add(id);
                    else Walk(child);
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr) Walk(item);
            }
        }
        foreach (var job in jobs) Walk(job);
        return into.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>作业尝试引用的任务记录（与尝试面板读的是同一份：任务表）。记录已不在任务表的如实不带。</summary>
    List<GenerateRecord> TaskRecordsOf(IEnumerable<UiSplitJobRow> rows) =>
        JobTaskIds(rows.Select(r => (JsonNode?)JsonNode.Parse(r.Json)))
            .Select(id => _tasks.Get(id)?.Record)
            .OfType<GenerateRecord>()
            .ToList();

    /// <summary>任务记录的产物引用（规范形）：恢复后任务的产物字节随工程走，才可用。</summary>
    static List<string> TaskAssetRefs(IEnumerable<GenerateRecord> tasks) =>
        tasks.SelectMany(t => t.ResultVariantIds).Select(v => CanonicalRef(v.ToString()))
            .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>tasks.json 顶层：`{ "tasks": [...] }`（作业尝试引用的生成任务记录，形状与任务表原文一致）。</summary>
    public sealed class TasksFile
    {
        [JsonPropertyName("tasks")]
        public List<GenerateRecord> Tasks { get; set; } = new();
    }

    static byte[] SerializeTasks(IEnumerable<GenerateRecord> tasks) =>
        JsonSerializer.SerializeToUtf8Bytes(new TasksFile { Tasks = tasks.ToList() }, TaskJsonOpts);

    /// <summary>
    /// 任务记录归属校验（导入 / check / commit 共用）：必须有 taskId 且属于本界面，坏的整份拒收。
    /// 缺 tasks 即空列表（老工程没有任务记录，恢复后尝试只是没有提示词）。
    /// </summary>
    static List<GenerateRecord> ValidateTasks(IEnumerable<GenerateRecord> tasks, ProjectManifest manifest)
    {
        var list = tasks.ToList();
        foreach (var t in list)
        {
            if (string.IsNullOrWhiteSpace(t.TaskId)) throw new ProjectFileRefusedException(400, "任务记录缺 taskId");
            if (t.ScreenId != manifest.ScreenId)
                throw new ProjectFileRefusedException(400, $"任务 {t.TaskId} 不属于本界面（属于 {t.ScreenId}）");
        }
        return list;
    }

    /// <summary>读 tasks.json（缺条目 = 无任务记录）；解析失败整份拒收。</summary>
    static List<GenerateRecord> ParseTasksFileOrRefuse(ZipArchive zip, ProjectManifest manifest)
    {
        if (ReadEntry(zip, "tasks.json") is not { } bytes) return new List<GenerateRecord>();
        TasksFile? file;
        try { file = JsonSerializer.Deserialize<TasksFile>(bytes, TaskJsonOpts); }
        catch (JsonException ex) { throw new ProjectFileRefusedException(400, $"tasks.json 解析失败: {ex.Message}"); }
        return ValidateTasks(file?.Tasks ?? new List<GenerateRecord>(), manifest);
    }

    /// <summary>
    /// 本地快照读侧用：界面当前版本的拆 UI 作业原文 + 作业引用的资产引用 + 作业尝试引用的任务记录（{ jobs, assetRefs, tasks }）。
    /// 快照按 assetRefs 缓存字节，恢复 check 报缺的资产也用同一串，两端缓存键一致。
    /// </summary>
    public byte[] JobsJson(string screenId, string versionKey)
    {
        if (_store.GetScreen(screenId) == null)
            throw new ProjectFileRefusedException(404, $"界面不存在: '{screenId}'");
        var rows = _store.ListUiSplitJobs(screenId, versionKey);
        var nodes = rows.Select(r => (JsonNode?)JsonNode.Parse(r.Json)).ToArray();
        var tasks = TaskRecordsOf(rows);
        var assetRefs = JobAssetRefs(nodes).Concat(TaskAssetRefs(tasks)).Distinct(StringComparer.Ordinal);
        var body = new JsonObject
        {
            ["assetRefs"] = new JsonArray(assetRefs.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
            ["jobs"] = new JsonArray(nodes),
            ["tasks"] = JsonSerializer.SerializeToNode(tasks, TaskJsonOpts),
        };
        return Encoding.UTF8.GetBytes(body.ToJsonString(DocWriteOpts));
    }

    /// <summary>sessions.json 的一条：会话元数据 + 两轨原文（展示卡与 LLM 保真日志，按写入序，不截断不重写）。</summary>
    public sealed record ExportedSession(
        string SessionId, string Title, string Status, long CreatedAt, long UpdatedAt,
        List<AgentChatMessage> Messages, List<AgentLlmMessage> Llm);

    /// <summary>sessions.json 顶层：`{ "sessions": [...] }`。</summary>
    public sealed class SessionsFile
    {
        [JsonPropertyName("sessions")]
        public List<ExportedSession> Sessions { get; set; } = new();
    }

    /// <summary>增量恢复第 1 步请求：本地清单（工程清单形状）+ 本地的文档/会话态 + 本地会话号；缺哪件后端报哪件。</summary>
    public sealed class RestoreCheckRequest
    {
        [JsonPropertyName("manifest")] public ProjectManifest Manifest { get; set; } = new();
        [JsonPropertyName("layerdoc")] public JsonObject? LayerDoc { get; set; }
        [JsonPropertyName("session")] public JsonNode? Session { get; set; }
        [JsonPropertyName("sessionIds")] public List<string> SessionIds { get; set; } = new();
        [JsonPropertyName("jobs")] public List<JsonObject> Jobs { get; set; } = new();
        [JsonPropertyName("tasks")] public List<GenerateRecord> Tasks { get; set; } = new();
    }

    /// <summary>增量恢复第 3 步请求：只带缺的那几件（缺哪件带哪件，其余留空）。</summary>
    public sealed class RestoreCommitRequest
    {
        [JsonPropertyName("manifest")] public ProjectManifest Manifest { get; set; } = new();
        [JsonPropertyName("layerdoc")] public JsonObject? LayerDoc { get; set; }
        [JsonPropertyName("session")] public JsonNode? Session { get; set; }
        [JsonPropertyName("jobs")] public List<JsonObject> Jobs { get; set; } = new();
        [JsonPropertyName("tasks")] public List<GenerateRecord> Tasks { get; set; } = new();
        [JsonPropertyName("compositeVariantId")] public string? CompositeVariantId { get; set; }
    }

    /// <summary>读 sessions.json（缺条目 = 空列表）；解析失败或缺 sessionId 整份拒收。</summary>
    static List<ExportedSession> ParseSessionsOrRefuse(ZipArchive zip) =>
        ReadEntry(zip, "sessions.json") is { } bytes ? ParseSessionsFileOrRefuse(bytes) : new List<ExportedSession>();

    /// <summary>解析 sessions.json 原文（zip 条目与增量恢复上传共用）。</summary>
    static List<ExportedSession> ParseSessionsFileOrRefuse(byte[] bytes)
    {
        SessionsFile? file;
        try { file = JsonSerializer.Deserialize<SessionsFile>(bytes, SessionsReadOpts); }
        catch (JsonException ex) { throw new ProjectFileRefusedException(400, $"sessions.json 解析失败: {ex.Message}"); }
        if (file == null) throw new ProjectFileRefusedException(400, "sessions.json 为空");
        foreach (var s in file.Sessions)
            if (string.IsNullOrWhiteSpace(s.SessionId))
                throw new ProjectFileRefusedException(400, "sessions.json 有会话缺 sessionId");
        return file.Sessions;
    }

    /// <summary>读 jobs.json（缺条目 = 无作业）；解析失败或结构不对整份拒收。</summary>
    static List<JsonObject> ParseJobsFileOrRefuse(ZipArchive zip)
    {
        if (ReadEntry(zip, "jobs.json") is not { } bytes) return new List<JsonObject>();
        JsonNode? node;
        try { node = JsonNode.Parse(bytes); }
        catch (JsonException ex) { throw new ProjectFileRefusedException(400, $"jobs.json 解析失败: {ex.Message}"); }
        if (node?["jobs"] is not JsonArray arr) throw new ProjectFileRefusedException(400, "jobs.json 缺 jobs 数组");
        return arr.Select(n => n as JsonObject ?? throw new ProjectFileRefusedException(400, "jobs.json 的作业不是对象")).ToList();
    }

    /// <summary>作业正文解析 + 归属校验（导入 / check / commit 共用）：作业必须属于本界面的本版本，坏的整份拒收。</summary>
    static List<ParsedJob> ParseJobsOrRefuse(IEnumerable<JsonObject> nodes, ProjectManifest manifest)
    {
        var list = new List<ParsedJob>();
        foreach (var node in nodes)
        {
            var json = node.ToJsonString(DocWriteOpts);
            UiSplitJob? job;
            try { job = JsonSerializer.Deserialize<UiSplitJob>(json, UiSplitJson.Opts); }
            catch (JsonException ex) { throw new ProjectFileRefusedException(400, $"作业正文解析失败: {ex.Message}"); }
            if (job == null || string.IsNullOrWhiteSpace(job.JobId))
                throw new ProjectFileRefusedException(400, "作业缺 jobId");
            if (job.ScreenId != manifest.ScreenId)
                throw new ProjectFileRefusedException(400, $"作业 {job.JobId} 不属于本界面（属于 {job.ScreenId}）");
            if (job.SourceVersionKey != manifest.VersionKey)
                throw new ProjectFileRefusedException(400, $"作业 {job.JobId} 不属于工程的版本（{job.SourceVersionKey}）");
            list.Add(new ParsedJob(node, json, job));
        }
        return list;
    }

    /// <summary>导出该界面下全部 agent 会话（两轨全量）。无会话时返回空列表（不写 sessions.json 条目）。</summary>
    List<ExportedSession> ExportSessions(string screenId)
    {
        var list = new List<ExportedSession>();
        foreach (var s in _store.ListAgentSessions(screenId))
            list.Add(new ExportedSession(s.SessionId, s.Title, s.Status, s.CreatedAt, s.UpdatedAt,
                _store.ListAgentMessages(s.SessionId, null, null).Messages,
                _store.ListAgentLlm(s.SessionId)));
        return list;
    }

    /// <summary>该界面的 sessions.json 原文（两轨全量）。工程 zip 与 GET /api/agent/sessions/export 共用这一出口。</summary>
    public byte[] SessionsJson(string screenId) => SerializeSessions(ExportSessions(screenId));

    /// <summary>GET /api/agent/sessions/export：sessions.json 原文 + 会话号（逗号分隔，同一次读库，前端快照索引用）。</summary>
    public (byte[] Bytes, string Ids) SessionsExport(string screenId)
    {
        var sessions = ExportSessions(screenId);
        return (SerializeSessions(sessions), string.Join(",", sessions.Select(s => s.SessionId)));
    }

    static byte[] SerializeSessions(IReadOnlyList<ExportedSession> sessions) =>
        JsonSerializer.SerializeToUtf8Bytes(new SessionsFile { Sessions = sessions.ToList() }, ManifestWriteOpts);

    byte[] BuildZip(BuildArgs args)
    {
        // 1) 资产字节先全部取齐、校验通过，再动 zip——取不到就整份拒导（不出半份工程）。
        var assets = new List<(ProjectAssetEntry Entry, byte[] Bytes)>();
        var seenRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in args.Refs)
        {
            if (!seenRefs.Add(reference)) continue;
            var (bytes, error) = ResolveRef(args.Screen.ScreenId, reference);
            if (bytes == null)
            {
                if (error == null) continue; // 空引用 / 会话内临时图：没有可搬的字节，跳过
                throw new InvalidOperationException($"工程导出被拒：{error}");
            }
            var (ext, kind) = RefShapeOf(args.Screen.ScreenId, reference);
            assets.Add((new ProjectAssetEntry
            {
                Ref = reference,
                Path = $"assets/{assets.Count + 1:D4}.{ext}",
                Kind = KindName(kind),
                Bytes = bytes.LongLength,
                Sha256 = Sha256Of(bytes),
            }, bytes));
        }

        // 2) 代表图：草稿无改动 = 版本代表图就是当前画面；有改动先尝试后端合成器，合成器不支持的层
        //    （曲线层 / 启用中的蒙版）如实降级为版本代表图并在清单里标 compositeStale（不伪造、不静默）。
        var manifest = new ProjectManifest
        {
            Format = Format,
            SchemaVersion = CurrentSchemaVersion,
            ScreenId = args.Screen.ScreenId,
            Name = args.Screen.Name,
            ExportedAt = DateTime.UtcNow.ToString("o"),
            Layout = ParseNodeOrNull(args.Screen.LayoutJson),
            SessionCount = args.Sessions.Count,
            Assets = assets.Select(a => a.Entry).ToList(),
        };
        byte[]? composite = null;
        if (args.Version is { } version)
        {
            (composite, var compositeStale) = CompositeOf(args, version);
            manifest.VersionKey = version.VersionKey;
            manifest.Width = args.Width;
            manifest.Height = args.Height;
            manifest.CreatedAt = version.CreatedAt;
            manifest.DraftHasChanges = args.DraftHasChanges;
            manifest.CompositeStale = compositeStale;
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestWriteOpts));
            if (args.DocJson != null) WriteEntry(zip, "layerdoc.json", Encoding.UTF8.GetBytes(args.DocJson));
            if (!string.IsNullOrWhiteSpace(args.SessionJson))
                WriteEntry(zip, "session.json", Encoding.UTF8.GetBytes(args.SessionJson));
            if (args.Sessions.Count > 0)
                WriteEntry(zip, "sessions.json", SerializeSessions(args.Sessions));
            if (args.Jobs.Count > 0) WriteEntry(zip, "jobs.json", SerializeJobs(args.Jobs));
            if (args.Tasks.Count > 0) WriteEntry(zip, "tasks.json", SerializeTasks(args.Tasks));
            if (composite != null) WriteEntry(zip, "composite.png", composite);
            foreach (var (entry, bytes) in assets) WriteEntry(zip, entry.Path, bytes);
        }
        return ms.ToArray();
    }

    (byte[]? Composite, bool Stale) CompositeOf(BuildArgs args, VersionRow version)
    {
        var versionBytes = _assets.Load(VariantId.Parse(version.VariantId));
        if (!args.DraftHasChanges) return (versionBytes, false);
        try
        {
            var composed = LayerDocCompositor.Compose(args.DocJson!, new LayerDocCompositor.ComposeOptions
            {
                LoadImage = url =>
                {
                    var (bytes, _) = ResolveRef(args.Screen.ScreenId, url);
                    return bytes;
                },
            });
            return (composed, false);
        }
        catch (InvalidOperationException ex)
        {
            PipeLog.Warn(Module,
                $"草稿有改动但后端合成器不支持（{ex.Message}）；工程代表图退回版本图并标 compositeStale");
            return (versionBytes, true);
        }
    }

    static void WriteEntry(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
        // 固定时间戳：同一份内容导出两次字节一致（便于比对与缓存）。
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// 资产引用的唯一规范形：变体一律是裸 variantId（<c>scr_…/…/…/v0.png</c>），`/api/gen?id=` 直链与裸 id 同一份身份；
    /// 草稿像素块等非变体引用原样返回。收集处（文档 / 会话 / 作业）、缺件判定、字节去重都只认这一种形态。
    /// </summary>
    static string CanonicalRef(string reference) => VariantRefResolver.VariantIdOfRef(reference) ?? reference;

    /// <summary>文档三字段里的引用（层 url / sourceUrl / maskUrl），收集时已规范化。</summary>
    static void CollectDocRefs(JsonObject doc, List<string> into)
    {
        if (doc["layers"] is not JsonArray layers) return;
        foreach (var item in layers)
        {
            if (item is not JsonObject layer) continue;
            foreach (var field in PixelFields)
            {
                if (layer[field] is JsonValue v && v.TryGetValue<string>(out var reference) && !string.IsNullOrWhiteSpace(reference))
                    into.Add(CanonicalRef(reference));
            }
        }
    }

    /// <summary>会话态里的引用（参考图叠图的 url）。会话是自由形状 JSON，坏形状不猜。</summary>
    static void CollectSessionRefs(string? sessionJson, List<string> into)
    {
        if (string.IsNullOrWhiteSpace(sessionJson)) return;
        JsonNode? node;
        try { node = JsonNode.Parse(sessionJson); }
        catch (JsonException) { return; }
        if (node is not JsonObject session) return;
        if (session["reference"] is JsonObject reference
            && reference["url"] is JsonValue v && v.TryGetValue<string>(out var url) && !string.IsNullOrWhiteSpace(url))
            into.Add(CanonicalRef(url));
    }

    /// <summary>
    /// 引用 → 字节。草稿像素块走草稿存储；其它走变体（裸 id / /api/gen?id= 直链都认）。
    /// 返回 (null, null) = 空引用或会话内临时图（没有可搬的字节）；(null, 原因) = 本该有却没取到（拒导）。
    /// </summary>
    (byte[]? Bytes, string? Error) ResolveRef(string screenId, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return (null, null);
        if (reference.StartsWith(LayerDraftService.BlobRefPrefix, StringComparison.Ordinal))
        {
            var hash = reference[LayerDraftService.BlobRefPrefix.Length..];
            var blob = _drafts.GetBlob(screenId, hash);
            return blob == null
                ? (null, $"文档引用的草稿像素块不存在: {reference}")
                : (blob, null);
        }
        var variantRef = VariantRefResolver.VariantIdOfRef(reference);
        if (variantRef == null) return (null, null); // blob:/data:/本机路径等会话内引用：没有可搬字节
        var bytes = _assets.Load(VariantId.Parse(variantRef));
        return bytes == null
            ? (null, $"文档引用的资产不存在: {reference}")
            : (bytes, null);
    }

    /// <summary>引用的落盘形态：扩展名（zip 条目后缀）与资产大类（恢复时放回同一子目录）。</summary>
    (string Ext, AssetKind Kind) RefShapeOf(string screenId, string reference)
    {
        if (reference.StartsWith(LayerDraftService.BlobRefPrefix, StringComparison.Ordinal))
            return ("png", AssetKind.Layer);
        var variant = VariantId.Parse(VariantRefResolver.VariantIdOfRef(reference)!);
        if (!string.Equals(variant.ScreenId, screenId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"文档引用了别的界面的资产: {reference}（属于 {variant.ScreenId}，本工程是 {screenId}）；跨界面引用无法在同一身份下复原");
        var ext = string.IsNullOrWhiteSpace(variant.Ext) ? "png" : variant.Ext;
        var row = _store.GetVariant(variant.ToString());
        var kind = row == null ? AssetKind.Output : KindOfRelPath(row.RelPath);
        return (ext, kind);
    }

    static AssetKind KindOfRelPath(string relPath)
    {
        var normalized = AssetPaths.Normalize(relPath);
        if (normalized.Contains("/" + AssetPaths.LayerFolder + "/", StringComparison.Ordinal)) return AssetKind.Layer;
        if (normalized.Contains("/" + AssetPaths.FrameFolder + "/", StringComparison.Ordinal)) return AssetKind.Frame;
        return AssetKind.Output;
    }

    static string KindName(AssetKind kind) => kind switch
    {
        AssetKind.Layer => "layer",
        AssetKind.Frame => "frame",
        _ => "output",
    };

    static AssetKind KindOfName(string? name) => name switch
    {
        "layer" => AssetKind.Layer,
        "frame" => AssetKind.Frame,
        _ => AssetKind.Output,
    };

    // ---------------------------------------------------------------- 导入

    /// <summary>导入结果：恢复出来的身份 + 是否新建了界面/版本（前端据此提示）。</summary>
    public sealed record ImportResult(
        string ScreenId, string VersionKey, string Name, int Width, int Height,
        bool ScreenCreated, bool VersionCreated, bool LayoutRestored,
        int AssetCount, bool DraftHasChanges, int SessionsRestored, int SessionsSkipped);

    /// <summary>
    /// 导入一份工程：校验清单与 schema → 校验每个引用都能在本身份下复原 → 资产内容寻址落盘 →
    /// 补建界面/版本（缺才建）→ 把文档写进草稿（唯一草稿写入口）→ 恢复会话态。
    /// </summary>
    /// <exception cref="ProjectFileRefusedException">工程文件非法 / 版本不支持 / 引用无法复原（带 HTTP 状态与中文原因）。</exception>
    public ImportResult Import(byte[] zipBytes)
    {
        if (zipBytes == null || zipBytes.Length == 0)
            throw new ProjectFileRefusedException(400, "工程文件为空");

        using var zip = OpenZip(zipBytes);
        var manifestBytes = ReadEntry(zip, "manifest.json")
                            ?? throw new ProjectFileRefusedException(400, "不是合法的工程文件：缺少 manifest.json");
        var manifest = ParseManifest(manifestBytes);
        ValidateIdentity(manifest);
        CheckScreenWritable(manifest.ScreenId);
        // 无版本工程（VersionKey 为空）只带版面 + 会话，没有图层文档与代表图。
        var versioned = !string.IsNullOrWhiteSpace(manifest.VersionKey);
        JsonObject? docNode = null;
        if (versioned)
        {
            var docBytes = ReadEntry(zip, "layerdoc.json")
                           ?? throw new ProjectFileRefusedException(400, "工程文件缺少 layerdoc.json（图层文档）");
            string docJson;
            try { docJson = Encoding.UTF8.GetString(docBytes); }
            catch (Exception ex) { throw new ProjectFileRefusedException(400, $"layerdoc.json 不是 UTF-8 文本: {ex.Message}"); }
            docNode = ParseDocOrRefuse(docJson);
        }

        // agent 会话（可选；老工程无此条目）：落库前先解析校验，坏文件整份拒收，不留半截界面。
        var sessions = ParseSessionsOrRefuse(zip);
        var jobs = ParseJobsOrRefuse(ParseJobsFileOrRefuse(zip), manifest);
        var tasks = ParseTasksFileOrRefuse(zip, manifest);

        // 1) 已知引用的白名单：文档里的每个资产引用都必须出现在 manifest.assets 里（且路径能读到）
        var assetBytes = new Dictionary<string, (byte[] Bytes, AssetKind Kind)>(StringComparer.Ordinal);
        foreach (var entry in manifest.Assets)
        {
            if (string.IsNullOrWhiteSpace(entry.Ref) || string.IsNullOrWhiteSpace(entry.Path))
                throw new ProjectFileRefusedException(400, "manifest.json 的资产索引有条目缺 ref 或 path");
            var bytes = ReadEntry(zip, entry.Path)
                        ?? throw new ProjectFileRefusedException(400, $"工程文件缺少资产条目: {entry.Path}");
            VerifySha256(bytes, entry.Sha256, entry.Path);
            assetBytes[entry.Ref] = (bytes, KindOfName(entry.Kind));
        }
        var refs = new List<string>();
        if (docNode != null) CollectDocRefs(docNode, refs);
        var sessionJson = ReadEntry(zip, "session.json") is { } sessionBytes
            ? Encoding.UTF8.GetString(sessionBytes)
            : null;
        CollectSessionRefs(sessionJson, refs);
        refs.AddRange(JobAssetRefs(jobs.Select(j => (JsonNode)j.Node)));
        refs.AddRange(TaskAssetRefs(tasks));
        foreach (var reference in refs.Distinct(StringComparer.Ordinal))
        {
            if (!assetBytes.ContainsKey(reference) && IsPersistedRef(reference))
                throw new ProjectFileRefusedException(400,
                    $"文档引用了工程里没有的资产: {reference}（manifest.assets 未列出）");
        }

        // 2) 资产按原身份恢复（草稿像素块回哈希、变体回原 id），文档里的引用因此原样可用。
        foreach (var (reference, (bytes, kind)) in assetBytes)
            RestoreAsset(manifest.ScreenId, reference, bytes, kind);

        // 3) 新建版本才需要代表图（已有版本不动它）。
        string? compositeVariantId = null;
        if (versioned && _store.GetVersion(manifest.ScreenId, manifest.VersionKey) == null)
        {
            var composite = ReadEntry(zip, "composite.png")
                            ?? throw new ProjectFileRefusedException(400, "工程文件缺少 composite.png（新建版本需要代表图）");
            compositeVariantId = RegisterComposite(manifest.ScreenId, composite);
        }

        // 4) 界面 / 版本 / 草稿 / 会话：导入与增量恢复共用同一实现（ApplyProject）。
        return ApplyProject(manifest, docNode, sessionJson, sessions, jobs, tasks, compositeVariantId, assetBytes.Count, "import");
    }

    void AdvancePastJobTasks(UiSplitJob job)
    {
        foreach (var attempt in job.Elements.SelectMany(e => e.Attempts).Concat(job.JobAttempts))
            TaskIdSequence.AdvancePast(_store, attempt.TaskId);
        foreach (var rebuild in job.Rebuilds)
        {
            TaskIdSequence.AdvancePast(_store, rebuild.TaskId);
            foreach (var step in rebuild.Steps) TaskIdSequence.AdvancePast(_store, step.TaskId);
        }
    }

    /// <summary>
    /// 界面 / 版本 / 草稿 / 会话的落库：导入（zip）与增量恢复（commit）共用这一份（§18）。
    /// 资产字节须已先行恢复，这里只校验文档引用都已在后端；界面、版本缺才建（已有版本行不动）；
    /// 文档与草稿不同才写（草稿唯一写入口）；会话号已存在一律不动。
    /// </summary>
    ImportResult ApplyProject(ProjectManifest manifest, JsonObject? docNode, string? sessionJson,
        IReadOnlyList<ExportedSession> sessions, IReadOnlyList<ParsedJob> jobs, IReadOnlyList<GenerateRecord> tasks,
        string? compositeVariantId, int assetCount, string source)
    {
        var refs = new List<string>();
        if (docNode != null) CollectDocRefs(docNode, refs);
        CollectSessionRefs(sessionJson, refs);
        refs.AddRange(JobAssetRefs(jobs.Select(j => (JsonNode)j.Node)));
        refs.AddRange(TaskAssetRefs(tasks));
        foreach (var reference in refs.Distinct(StringComparer.Ordinal))
            if (IsPersistedRef(reference) && !AssetPresent(manifest.ScreenId, reference))
                throw new ProjectFileRefusedException(400, $"文档引用了后端没有的资产: {reference}（须先恢复该资产）");

        var now = DateTime.UtcNow.ToString("o");
        var screen = _store.GetScreen(manifest.ScreenId);
        var screenCreated = screen == null;
        if (screenCreated) screen = _store.CreateScreen(manifest.ScreenId, manifest.Name, now);
        // 版面只补空缺：后端已有版面不覆盖，没有（新建或被清空）才由工程带回
        var layoutWritten = false;
        if (manifest.Layout != null && screen!.LayoutJson == null)
        {
            _store.SetScreenLayout(manifest.ScreenId, manifest.Layout.ToJsonString(DocWriteOpts), now);
            layoutWritten = true;
        }

        var versionCreated = false;
        var hasChanges = false;
        if (!string.IsNullOrWhiteSpace(manifest.VersionKey))
        {
            var key = new LayerDraftKey(manifest.ScreenId, manifest.VersionKey);
            versionCreated = _store.GetVersion(manifest.ScreenId, manifest.VersionKey) == null;
            if (versionCreated)
            {
                if (docNode == null) throw new ProjectFileRefusedException(400, "新建版本缺少图层文档（layerdoc）");
                if (compositeVariantId == null) throw new ProjectFileRefusedException(400, "新建版本缺少代表图");
                _store.SaveVersion(new VersionRow(manifest.ScreenId, manifest.VersionKey, compositeVariantId,
                    docNode.ToJsonString(DocWriteOpts), manifest.Width, manifest.Height, manifest.CreatedAt ?? now));
                // 指针前移到恢复出来的版本：用户打开界面看到的就是它。
                _store.SetCurrentVersion(manifest.ScreenId, manifest.VersionKey, now);
            }

            // 文档进草稿：Open 幂等建草稿；文档与草稿不同才经 WriteDocNoStep 写（草稿唯一写入口）。
            var draft = _drafts.Open(key);
            if (docNode != null && !JsonNode.DeepEquals(JsonNode.Parse(draft.Doc), docNode))
            {
                var written = _drafts.WriteDocNoStep(key, _ => docNode!.ToJsonString(DocWriteOpts), "工程文件导入");
                if (written.Outcome == LayerDraftOutcome.NotFound)
                    throw new InvalidOperationException("工程导入时草稿不存在（Open 之后不可能）");
                draft = _drafts.Get(key) ?? draft;
            }
            if (!string.IsNullOrWhiteSpace(sessionJson))
                _drafts.SetSession(key, sessionJson);
            hasChanges = _drafts.HasChanges(draft);
        }

        var (sessionsRestored, sessionsSkipped) = ApplySessions(manifest.ScreenId, sessions);

        // 任务记录先于作业落库：尝试面板按任务号从任务表取提示词 / 产物。库里已有同号的不动（计数跳过）。
        var tasksRestored = 0;
        var tasksSkipped = 0;
        foreach (var t in tasks)
        {
            TaskIdSequence.AdvancePast(_store, t.TaskId);
            if (_tasks.AdoptRestored(t)) tasksRestored++;
            else tasksSkipped++;
        }

        // 拆 UI 作业：正文原文落库（insert-only；同号已存在 = 不动、计数跳过，commit 前置校验已先行 409）
        var jobsRestored = 0;
        var jobsSkipped = 0;
        foreach (var j in jobs)
        {
            // 作业里带着旧进程的任务号（尝试/重建步骤）：先推序号，之后的新提交才不会分到同一个号（同号 = 待审与已采用串线）。
            AdvancePastJobTasks(j.Job);
            if (_store.TrySaveUiSplitJob(UiSplitJobRows.FromJson(j.Job, j.Json, 0), 0)) jobsRestored++;
            else jobsSkipped++;
        }

        PipeLog.Info(Module,
            $"{source} screen={manifest.ScreenId} version={manifest.VersionKey} assets={assetCount} " +
            $"screenCreated={screenCreated} versionCreated={versionCreated} hasChanges={hasChanges} " +
            $"sessionsRestored={sessionsRestored} sessionsSkipped={sessionsSkipped} jobsRestored={jobsRestored} jobsSkipped={jobsSkipped} " +
            $"tasksRestored={tasksRestored} tasksSkipped={tasksSkipped}");
        return new ImportResult(
            manifest.ScreenId, manifest.VersionKey, screen!.Name, manifest.Width, manifest.Height,
            screenCreated, versionCreated, layoutWritten,
            assetCount, hasChanges, sessionsRestored, sessionsSkipped);
    }

    /// <summary>
    /// agent 会话落库（导入 / 增量恢复的会话上传共用）：会话号已存在一律不动，
    /// 不合并、不覆盖日志。消息与 LLM 轨经 AppendAgentLlm 落轨时统一剥离看图附图。
    /// </summary>
    (int Restored, int Skipped) ApplySessions(string screenId, IReadOnlyList<ExportedSession> sessions)
    {
        var restored = 0;
        var skipped = 0;
        foreach (var s in sessions)
        {
            if (_store.AgentSessionIdTaken(s.SessionId)) { skipped++; continue; }
            _store.CreateAgentSession(new AgentSessionRow
            {
                SessionId = s.SessionId, ScreenId = screenId,
                Title = s.Title, Status = s.Status, CreatedAt = s.CreatedAt, UpdatedAt = s.UpdatedAt,
            });
            foreach (var m in s.Messages) _store.AppendAgentMessage(s.SessionId, m);
            foreach (var e in s.Llm) _store.AppendAgentLlm(s.SessionId, e);
            _store.TouchAgentSession(s.SessionId, s.UpdatedAt); // 追加会把 updated_at 顶成现在，回写原值
            restored++;
        }
        return (restored, skipped);
    }

    // ---------------------------------------------------------------- 增量恢复（check → 上传缺的字节 → commit）

    /// <summary>增量恢复第 1 步的结果：后端缺哪些件。全部为空/false = 客户端什么也不做。</summary>
    public sealed record RestoreCheckResult(
        bool ScreenMissing, bool LayoutMissing, bool VersionMissing, bool DraftMissing,
        IReadOnlyList<string> MissingAssets, IReadOnlyList<string> MissingSessionIds, IReadOnlyList<string> MissingJobIds);

    /// <summary>
    /// 增量恢复第 1 步（只读）：对照本地清单报告后端缺哪些件。界面、版本、草稿、资产字节、会话号各自独立判定。
    /// 草稿缺 = 没有草稿，或草稿的文档 / 会话态与本地不同（与导入的写入判据一致）。
    /// </summary>
    public RestoreCheckResult Check(string body)
    {
        var req = ParseBodyOrRefuse<RestoreCheckRequest>(body);
        var manifest = req.Manifest;
        CheckManifest(manifest);
        CheckScreenWritable(manifest.ScreenId);
        var screen = _store.GetScreen(manifest.ScreenId);
        var screenMissing = screen == null;
        // 版面只在界面新建时写入，已有界面只补空缺（不覆盖后端现有版面）
        var layoutMissing = manifest.Layout != null && screen?.LayoutJson == null;
        var versionMissing = false;
        var draftMissing = false;
        if (!string.IsNullOrWhiteSpace(manifest.VersionKey))
        {
            if (req.LayerDoc == null) throw new ProjectFileRefusedException(400, "检查恢复缺少图层文档（layerdoc）");
            var key = new LayerDraftKey(manifest.ScreenId, manifest.VersionKey);
            versionMissing = _store.GetVersion(manifest.ScreenId, manifest.VersionKey) == null;
            draftMissing = versionMissing || !DraftMatches(key, req.LayerDoc, req.Session);
        }
        var jobs = ParseJobsOrRefuse(req.Jobs, manifest);
        var tasks = ValidateTasks(req.Tasks, manifest);
        // 资产 = 工程清单的资产 ∪ 作业引用的资产 ∪ 任务产物（作业引用的 extracted 结果等也要回到后端），按规范形去重；缺的是其中后端没有的
        var allAssets = manifest.Assets.Select(a => CanonicalRef(a.Ref))
            .Concat(JobAssetRefs(jobs.Select(j => (JsonNode)j.Node)))
            .Concat(TaskAssetRefs(tasks))
            .Where(IsPersistedRef)
            .Distinct(StringComparer.Ordinal).ToList();
        var missingAssets = allAssets.Where(r => !AssetPresent(manifest.ScreenId, r)).ToList();
        var missingSessions = req.SessionIds.Where(id => !_store.AgentSessionIdTaken(id)).ToList();
        var missingJobs = jobs.Where(j => _store.GetUiSplitJob(manifest.ScreenId, j.Job.JobId) == null)
            .Select(j => j.Job.JobId).ToList();
        PipeLog.Info(Module,
            $"restore check screen={manifest.ScreenId} version={manifest.VersionKey} screenMissing={screenMissing} " +
            $"layoutMissing={layoutMissing} versionMissing={versionMissing} draftMissing={draftMissing} " +
            $"missingAssets={missingAssets.Count}/{allAssets.Count} missingSessions={missingSessions.Count}/{req.SessionIds.Count} " +
            $"missingJobs={missingJobs.Count}/{jobs.Count}");
        return new RestoreCheckResult(screenMissing, layoutMissing, versionMissing, draftMissing,
            missingAssets, missingSessions, missingJobs);
    }

    /// <summary>增量恢复第 2 步：上传一块缺的资产字节（sha256 校验后走 RestoreAsset，与导入同一实现）。</summary>
    public void RestoreAssetBytes(string screenId, string reference, byte[] bytes, string sha256, string kind)
    {
        CheckScreenWritable(screenId);
        VerifySha256(bytes, sha256, reference);
        RestoreAsset(screenId, reference, bytes, KindOfName(kind));
    }

    /// <summary>增量恢复第 2 步：上传缺的代表图（sha256 校验后走 RegisterComposite，与导入同一实现）。返回代表图 variantId。</summary>
    public string RestoreCompositeBytes(string screenId, byte[] bytes, string sha256)
    {
        CheckScreenWritable(screenId);
        VerifySha256(bytes, sha256, "composite.png");
        return RegisterComposite(screenId, bytes);
    }

    /// <summary>增量恢复第 3 步：补齐缺的元数据件（界面/版本/文档/会话），复用 ApplyProject。资产与代表图须已先上传。</summary>
    public ImportResult Commit(string body)
    {
        var req = ParseBodyOrRefuse<RestoreCommitRequest>(body);
        var manifest = req.Manifest;
        CheckManifest(manifest);
        CheckScreenWritable(manifest.ScreenId);
        var jobs = ParseJobsOrRefuse(req.Jobs, manifest);
        var tasks = ValidateTasks(req.Tasks, manifest);
        var takenJobs =jobs.Where(j => _store.GetUiSplitJob(manifest.ScreenId, j.Job.JobId) != null)
            .Select(j => j.Job.JobId).ToList();
        if (takenJobs.Count > 0)
            throw new ProjectFileRefusedException(409,
                $"恢复的作业号已被占用，界面未恢复: {string.Join(", ", takenJobs)}");
        if (req.CompositeVariantId is { } compositeId)
        {
            var composite = VariantId.Parse(compositeId);
            if (composite.ScreenId != manifest.ScreenId || _assets.PathOf(composite) == null)
                throw new ProjectFileRefusedException(400, $"代表图不存在或不属于该界面，请先上传: {compositeId}");
        }
        // 会话不走 commit：原文由 RestoreSessions 整份上传（界面须先在本步建好）
        return ApplyProject(manifest, req.LayerDoc, req.Session?.ToJsonString(DocWriteOpts), new List<ExportedSession>(), jobs, tasks,
            req.CompositeVariantId, manifest.Assets.Count, "restore");
    }

    /// <summary>
    /// 增量恢复会话（界面须已存在）：sessions.json 原文整份上传，按会话号幂等落库（与导入同一份 ApplySessions）。
    /// 已占用的会话号不动、计入 skipped；返回 (恢复, 跳过) 计数。
    /// </summary>
    public (int Restored, int Skipped) RestoreSessions(string screenId, byte[] bytes)
    {
        CheckScreenWritable(screenId);
        if (_store.GetScreen(screenId) == null)
            throw new ProjectFileRefusedException(409, $"界面不存在，须先恢复界面: {screenId}");
        var counts = ApplySessions(screenId, ParseSessionsFileOrRefuse(bytes));
        PipeLog.Info(Module, $"restore sessions screen={screenId} restored={counts.Restored} skipped={counts.Skipped}");
        return counts;
    }

    /// <summary>界面 id 闸门（导入与增量恢复共用）：安全路径段才放行（资产按 screenId 落盘，路径安全是底线）。</summary>
    public void CheckScreenWritable(string screenId)
    {
        if (!AssetStore.IsSafePathSegment(screenId))
            throw new ProjectFileRefusedException(400, $"screenId 不是安全路径段: {screenId}");
    }

    /// <summary>后端是否已有该持久引用的字节（草稿像素块看盘上文件，变体看资产索引；都不读字节）。</summary>
    bool AssetPresent(string screenId, string reference)
    {
        if (reference.StartsWith(LayerDraftService.BlobRefPrefix, StringComparison.Ordinal))
            return _drafts.HasBlob(screenId, reference[LayerDraftService.BlobRefPrefix.Length..]);
        return _assets.PathOf(VariantId.Parse(VariantRefResolver.VariantIdOfRef(reference)!)) != null;
    }

    /// <summary>草稿是否已与本地一致：没有草稿 = 不一致；文档结构相等，且本地有会话态时会话态也相等。</summary>
    bool DraftMatches(LayerDraftKey key, JsonObject doc, JsonNode? session)
    {
        var draft = _drafts.Get(key);
        if (draft == null || !JsonNode.DeepEquals(JsonNode.Parse(draft.Doc), doc)) return false;
        return session == null || JsonNode.DeepEquals(JsonNode.Parse(_drafts.GetSession(key) ?? "null"), session);
    }

    /// <summary>上传的字节必须与声明的 sha256 一致（内容寻址的唯一校验口，导入与增量恢复共用）。</summary>
    static void VerifySha256(byte[] bytes, string? expected, string label)
    {
        var actual = Sha256Of(bytes);
        if (!string.IsNullOrEmpty(expected) && !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new ProjectFileRefusedException(400,
                $"资产字节与清单哈希不符: {label}（清单 {expected}，实际 {actual}）");
    }

    static void CheckManifest(ProjectManifest manifest)
    {
        ValidateManifestShape(manifest);
        ValidateIdentity(manifest);
    }

    static T ParseBodyOrRefuse<T>(string body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, SessionsReadOpts)
                   ?? throw new ProjectFileRefusedException(400, "请求体为空");
        }
        catch (JsonException ex)
        {
            throw new ProjectFileRefusedException(400, $"请求体解析失败: {ex.Message}");
        }
    }

    static ZipArchive OpenZip(byte[] bytes)
    {
        try
        {
            return new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        }
        catch (InvalidDataException ex)
        {
            throw new ProjectFileRefusedException(400, $"不是合法的 zip 工程文件: {ex.Message}");
        }
    }

    /// <summary>按条目名读字节；名字里带 .. / 绝对路径 = 拒收（zip 穿越）。不存在返回 null。</summary>
    static byte[]? ReadEntry(ZipArchive zip, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(path))
            throw new ProjectFileRefusedException(400, $"工程文件条目路径非法: {path}");
        var entry = zip.GetEntry(path);
        if (entry == null) return null;
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    ProjectManifest ParseManifest(byte[] bytes)
    {
        ProjectManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ProjectManifest>(bytes, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
            });
        }
        catch (JsonException ex)
        {
            throw new ProjectFileRefusedException(400, $"manifest.json 解析失败: {ex.Message}");
        }
        if (manifest == null) throw new ProjectFileRefusedException(400, "manifest.json 为空");
        ValidateManifestShape(manifest);
        return manifest;
    }

    static void ValidateManifestShape(ProjectManifest manifest)
    {
        if (!string.Equals(manifest.Format, Format, StringComparison.Ordinal))
            throw new ProjectFileRefusedException(400,
                $"不是本产品的工程文件（format='{manifest.Format}'，需要 '{Format}'）");
        if (manifest.SchemaVersion != CurrentSchemaVersion)
            throw new ProjectFileRefusedException(400,
                $"工程文件 schemaVersion={manifest.SchemaVersion} 不受支持（本服务只支持 {CurrentSchemaVersion}）；" +
                "请用相同或更新的版本导出/导入，不做静默兼容");
        // 版面必须是 JSON 对象（导出即 ParseNodeOrNull 出来的对象）；字符串形态会被原样存成字面量，界面版面就废了
        if (manifest.Layout != null && manifest.Layout is not JsonObject)
            throw new ProjectFileRefusedException(400, "manifest.layout 必须是 JSON 对象（界面版面），不能是字符串");
    }

    static void ValidateIdentity(ProjectManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.ScreenId))
            throw new ProjectFileRefusedException(400, "manifest.json 缺少 screenId");
        if (!AssetStore.IsSafePathSegment(manifest.ScreenId))
            throw new ProjectFileRefusedException(400, $"manifest.json 的 screenId 不是安全路径段: {manifest.ScreenId}");
        if (manifest.VersionKey.Length > 256)
            throw new ProjectFileRefusedException(400, "manifest.json 的 versionKey 过长");
        if (string.IsNullOrWhiteSpace(manifest.Name))
            throw new ProjectFileRefusedException(400, "manifest.json 缺少 name");
        // 画布尺寸只属于有版本的工程（无版本形态不带 width/height）。
        if (!string.IsNullOrWhiteSpace(manifest.VersionKey) && (manifest.Width <= 0 || manifest.Height <= 0))
            throw new ProjectFileRefusedException(400, $"manifest.json 的画布尺寸非法: {manifest.Width}x{manifest.Height}");
    }

    static JsonObject ParseDocOrRefuse(string docJson)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(docJson); }
        catch (JsonException ex)
        {
            throw new ProjectFileRefusedException(400, $"layerdoc.json 不是合法 JSON: {ex.Message}");
        }
        return node as JsonObject
               ?? throw new ProjectFileRefusedException(400, "layerdoc.json 必须是 JSON 对象");
    }

    /// <summary>只有这两类引用是可以搬的持久引用；其余（blob:/data:/本机路径/空）在工程里没有对应字节，跳过。</summary>
    static bool IsPersistedRef(string reference)
        => !string.IsNullOrWhiteSpace(reference)
           && (reference.StartsWith(LayerDraftService.BlobRefPrefix, StringComparison.Ordinal)
               || VariantRefResolver.VariantIdOfRef(reference) != null);

    /// <summary>
    /// 按原身份恢复一份资产字节。已在盘上 = 视为已恢复（同身份只可能同内容，本产品无覆盖式资产写入口）；
    /// 草稿像素块走 PutBlob（内容寻址，同字节同 hash）；变体走 AssetStore 的两个既有写入口。
    /// </summary>
    void RestoreAsset(string screenId, string reference, byte[] bytes, AssetKind kind)
    {
        if (reference.StartsWith(LayerDraftService.BlobRefPrefix, StringComparison.Ordinal))
        {
            var hash = _drafts.PutBlob(screenId, bytes);
            var declared = reference[LayerDraftService.BlobRefPrefix.Length..];
            if (!string.Equals(hash, declared, StringComparison.Ordinal))
                throw new ProjectFileRefusedException(400,
                    $"草稿像素块内容与引用不符: {reference}（实际哈希 {hash}）");
            return;
        }

        var variantRef = VariantRefResolver.VariantIdOfRef(reference)
                         ?? throw new ProjectFileRefusedException(400, $"资产引用无法解析: {reference}");
        var variant = VariantId.Parse(variantRef);
        if (!string.Equals(variant.ScreenId, screenId, StringComparison.Ordinal))
            throw new ProjectFileRefusedException(400,
                $"资产 {reference} 属于界面 {variant.ScreenId}，与工程身份 {screenId} 不一致（跨界面引用无法复原）");
        if (_assets.PathOf(variant) != null) return; // 同 id 已存在：内容即本次字节，无需重写

        if (variant.TaskId.StartsWith("ref_", StringComparison.Ordinal))
        {
            // 内容寻址：task 段就是 ref_<字节哈希>，重新登记必须落回同一个 id。
            var hash = variant.TaskId["ref_".Length..];
            // id 的哈希段是内容 sha256 的前缀（新登记 16 位；旧代表图曾用完整 64 位），至少 16 位且须为内容前缀
            if (hash.Length < 16 || !Sha256Of(bytes).StartsWith(hash, StringComparison.Ordinal))
                throw new ProjectFileRefusedException(400,
                    $"内容寻址资产字节与 id 不符: {reference}（id 里是 {hash}，实际 {Sha256Of(bytes)}）");
            var saved = _assets.SaveContentAddressed(screenId, variant.ContentId, hash, bytes, variant.Ext, kind);
            if (saved.ToString() != variant.ToString())
                throw new InvalidOperationException($"资产恢复后的 id 与引用不一致: {saved} vs {variant}");
            return;
        }

        try
        {
            var saved = _assets.Save(screenId, variant.ContentId, variant.TaskId, variant.VariantIndex, bytes, variant.Ext,
                publishChange: false, kind);
            if (saved.ToString() != variant.ToString())
                throw new InvalidOperationException($"资产恢复后的 id 与引用不一致: {saved} vs {variant}");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("已存在", StringComparison.Ordinal))
        {
            // 并发/重复导入：同 id 已被另一个请求写好，按已恢复处理。
            if (_assets.PathOf(variant) == null) throw;
        }
    }

    /// <summary>代表图登记（与 ScreenVersionSaver 的 versioncomp- 约定同口径，内容寻址）。</summary>
    string RegisterComposite(string screenId, byte[] png)
    {
        var contentId = "versioncomp-" + screenId;
        if (!AssetStore.IsSafePathSegment(contentId))
            throw new ProjectFileRefusedException(400, $"界面 id 不能作为代表图资产的身份: {screenId}");
        var id = _assets.SaveContentAddressed(screenId, contentId, ScreenVersionSaver.HashOf(png), png, "png", AssetKind.Output);
        return id.ToString();
    }

    /// <summary>从 zip 里读回清单（导出后自检用；读失败返回 null）。</summary>
    ProjectManifest? ReadManifestFromZip(byte[] zipBytes)
    {
        try
        {
            using var zip = OpenZip(zipBytes);
            var bytes = ReadEntry(zip, "manifest.json");
            if (bytes == null) return null;
            return JsonSerializer.Deserialize<ProjectManifest>(bytes, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
            });
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 小工具

    static int? ReadInt(JsonObject? obj, string name)
        => obj?[name] is JsonValue v && v.TryGetValue<double>(out var d) ? (int)Math.Round(d) : null;

    static JsonNode? ParseNodeOrNull(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }

    static string Sha256Of(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>工程文件被业务拒绝（带 HTTP 状态：400 格式/身份非法、404 导出的界面/版本不存在）。</summary>
public sealed class ProjectFileRefusedException : Exception
{
    public int Status { get; }

    public ProjectFileRefusedException(int status, string message) : base(message)
    {
        Status = status;
    }
}

/// <summary>
/// 工程清单（manifest.json）。字段是**对外契约**（导入端校验的就是这些），改形状必须同时升 schemaVersion。
/// </summary>
public sealed class ProjectManifest
{
    [JsonPropertyName("format")]
    public string Format { get; set; } = "";

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("screenId")]
    public string ScreenId { get; set; } = "";

    /// <summary>空 = 无版本形态（清单不带 versionKey/width/height/createdAt/draftHasChanges/compositeStale，也没有 layerdoc/composite）。</summary>
    [JsonPropertyName("versionKey")]
    public string VersionKey { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    /// <summary>版本创建时间（ISO-8601）。</summary>
    [JsonPropertyName("createdAt")]
    public string? CreatedAt { get; set; }

    [JsonPropertyName("exportedAt")]
    public string? ExportedAt { get; set; }

    /// <summary>界面版面 JSON（导出时的 superset 之一：版面随工程走；新建界面时一并恢复）。</summary>
    [JsonPropertyName("layout")]
    public JsonNode? Layout { get; set; }

    /// <summary>图层文档与已保存版本的差异（true = 工程里带的是未保存的编辑态）。</summary>
    [JsonPropertyName("draftHasChanges")]
    public bool DraftHasChanges { get; set; }

    /// <summary>代表图不是当前文档的合成结果（草稿有改动且后端合成器不支持曲线/蒙版）——预览会与文档不一致。</summary>
    [JsonPropertyName("compositeStale")]
    public bool CompositeStale { get; set; }

    /// <summary>随工程带出的 agent 会话数（sessions.json 的条数；老工程文件无此字段 = 0）。</summary>
    [JsonPropertyName("sessionCount")]
    public int SessionCount { get; set; }

    [JsonPropertyName("assets")]
    public List<ProjectAssetEntry> Assets { get; set; } = new();
}

/// <summary>清单里的一条资产索引：文档里的原引用 → zip 内路径 + 校验信息。</summary>
public sealed class ProjectAssetEntry
{
    /// <summary>文档里出现的原引用（draft-blob:&lt;hash&gt; 或变体 id / 资源直链）。</summary>
    [JsonPropertyName("ref")]
    public string Ref { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    /// <summary>恢复时的资产大类（output / layer / frame）。</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("bytes")]
    public long Bytes { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }
}
