using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Media;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Store;

namespace SpritePipeline.Core.Canvases;

/// <summary>
/// 版本草稿唯一业务入口（HTTP / 拆 UI 流水线共用，禁止各写一份草稿规则）。
/// 草稿 = 某一版的编辑中状态：图层文档 + 操作栈（每步一个独立步骤，可撤销/重做）。只在编辑器里可见，
/// 「保存」（落版本）不在本类，见 ScreenVersionSaver（施工方案 §3.3）。
/// 草稿另带编辑器会话状态（参考线、参考图叠图等）：随草稿正文一并落库（IStudioStore 的 JSON 列里，
/// 见 <see cref="LayerDraftRows"/> 信封），不进操作栈、不影响保存。
///
/// 持久化：草稿正文（文档 + revision + 会话）经 <see cref="IStudioStore"/>（SQLite layer_drafts，revision CAS）。
/// 操作栈只在进程内存（<see cref="LayerDraftHistory"/>，2026-11-16 定稿：不落盘，重启后撤销深度为 0，文档保留）。
/// 栈的推进与草稿 CAS 落库在 <see cref="LayerDraftHistory.Gate"/> 下同进同退。
/// 草稿像素块（人手改过的层缓冲/蒙版）是内容寻址文件 &lt;资产根&gt;/drafts/&lt;screenId&gt;/&lt;hash&gt;.png，
/// 不是资产：不进 variants 表、不进界面资产树。文档里以 draft-blob:&lt;hash&gt; 引用。
/// 每次写入经 EventHub 播 scope=drafts（screenId 走 canvasId 位）。
/// </summary>
public sealed class LayerDraftService
{
    public const string EventScope = "drafts";
    public const string BlobRefPrefix = "draft-blob:";

    /// <summary>撤销/重做是服务端相对状态的操作（不依赖客户端视图），撞 CAS 时内部重试。</summary>
    const int CasRetryLimit = 5;

    static readonly string[] AllowedActors = { "user", "agent:builtin", "agent:mcp" };
    static readonly Regex SegmentPattern = new(@"^[A-Za-z0-9_\-][A-Za-z0-9_\-.]{0,127}$", RegexOptions.CultureInvariant);
    static readonly Regex HashPattern = new(@"^[0-9a-f]{16}$", RegexOptions.CultureInvariant);
    static readonly Regex BlobRefPattern = new(@"draft-blob:([0-9a-f]{16})", RegexOptions.CultureInvariant);

    readonly IStudioStore _store;
    // 操作栈（进程内存，单例，由宿主持有并注入；本服务无状态）。
    readonly LayerDraftHistory _history;
    readonly EventHub? _events;
    // 草稿像素块的落盘根（<uiSplitRoot>/.gen/assets——与 AssetStore 同根，drafts 子目录归草稿）。
    readonly string _assetRoot;
    // 资产读取（种子尺寸、LoadReference）：宿主持有的共享实例（单根，与版本保存共用同一读取口径）。
    readonly AssetStore _assets;
    // 草稿文档写入观察者（拆 UI 维护工作底图备份）。null = 不通知。
    readonly ILayerDraftWriteObserver? _writeObserver;

    public LayerDraftService(IStudioStore store, LayerDraftHistory history, EventHub? events,
        string assetRoot, AssetStore assets, ILayerDraftWriteObserver? writeObserver = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _events = events;
        _assetRoot = assetRoot ?? throw new ArgumentNullException(nameof(assetRoot));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _writeObserver = writeObserver;
    }

    // ---- 读 ----

    /// <summary>取草稿；该键没有草稿返回 null（不抛错）。</summary>
    public LayerDraft? Get(LayerDraftKey key)
    {
        ValidateKey(key);
        // 与写路径同锁：文档行与栈必须来自同一个提交点（否则会读到"新文档 + 旧游标"的半截状态）。
        lock (_history.Gate)
        {
            return LoadDraft(key).Draft;
        }
    }

    /// <summary>取草稿的编辑器会话状态（原样 JSON 文本）；没有草稿或没写过会话返回 null。</summary>
    public string? GetSession(LayerDraftKey key)
    {
        ValidateKey(key);
        lock (_history.Gate)
        {
            return LoadDraft(key).Session;
        }
    }

    // ---- 建草稿 ----

    /// <summary>
    /// 取草稿；没有则建一份：版本条目自带 layerDoc（图层属于版本）就直接用；
    /// 没有则代表图单层底图。已有草稿时原样返回，不被种子覆盖（草稿是人正在改的状态）。
    /// </summary>
    public LayerDraft Open(LayerDraftKey key)
    {
        ValidateKey(key);
        lock (_history.Gate)
        {
            var loaded = LoadDraft(key);
            if (loaded.Draft != null) return loaded.Draft;
        }

        // 读种子（可能要解码代表图取尺寸）不持锁。
        var seedDoc = SeedDocOf(key);
        var now = DateTime.UtcNow;
        var created = new LayerDraft(key, 1, seedDoc, Array.Empty<LayerDraftStep>(), 0, now);
        lock (_history.Gate)
        {
            if (!_store.TrySaveLayerDraft(LayerDraftRows.ToRecord(created, null), 0))
            {
                // 并发下另一方先建好了：返回它的草稿（与本次 seed 无关）。
                var raced = LoadDraft(key).Draft
                    ?? throw new InvalidOperationException($"草稿建立冲突但读不回记录 key={Describe(key)}");
                return raced;
            }
            // 新草稿从空栈开始：内存里残留的栈（理论上只可能来自已删草稿）一律清掉。
            _history.Remove(key);
        }
        PipeLog.Info("LayerDraft", $"open created key={Describe(key)} rev=1");
        Publish(key, 1);
        Notify(key, created);
        return created;
    }

    // ---- 写步 ----

    /// <summary>
    /// 在 cursor 处追加一步：截断 cursor 之后的重做分支，docBefore 取当前文档，docAfter 为新文档。
    /// expectedRevision 与服务端不一致 = Conflict（带当前 revision，调用方重取后重算）。
    /// </summary>
    public LayerDraftResult PushStep(LayerDraftKey key, long expectedRevision, string actor, string label, string docAfter)
    {
        ValidateKey(key);
        ValidateActor(actor);
        ValidateDoc(docAfter, nameof(docAfter));
        var label0 = label ?? "";

        // 草稿 CAS 落库与栈推进同锁：落库成功才提交栈，失败则栈原样不动。
        LayerDraft next;
        long nextSeq;
        lock (_history.Gate)
        {
            var loaded = LoadDraft(key);
            if (loaded.Draft is not { } cur) return new LayerDraftResult(LayerDraftOutcome.NotFound, null);
            if (cur.Revision != expectedRevision)
            {
                PipeLog.Warn("LayerDraft", $"push conflict key={Describe(key)} expected={expectedRevision} current={cur.Revision}");
                return new LayerDraftResult(LayerDraftOutcome.Conflict, null, cur.Revision);
            }

            nextSeq = cur.Steps.Count == 0 ? 1 : cur.Steps.Max(s => s.Seq) + 1;
            var steps = cur.Steps.Take(cur.Cursor).ToList();
            steps.Add(new LayerDraftStep(nextSeq, actor, label0, cur.Doc, docAfter, DateTime.UtcNow));
            var now = DateTime.UtcNow;
            var nextDraft = new LayerDraft(key, cur.Revision + 1, docAfter, steps, steps.Count, now);

            if (!_store.TrySaveLayerDraft(LayerDraftRows.ToRecord(nextDraft, loaded.Session), cur.Revision))
            {
                var rev = LoadDraft(key).Draft?.Revision ?? 0;
                PipeLog.Warn("LayerDraft", $"push CAS lost key={Describe(key)} expected={cur.Revision} current={rev}");
                return new LayerDraftResult(LayerDraftOutcome.Conflict, null, rev);
            }
            // 淘汰后的真实栈（超预算时最旧步已被丢掉、游标已前移）。
            var committed = _history.Commit(key, steps, steps.Count);
            next = nextDraft with { Steps = committed.Steps, Cursor = committed.Cursor };
        }
        PipeLog.Info("LayerDraft", $"push key={Describe(key)} actor={actor} seq={nextSeq} cursor={next.Cursor} rev={next.Revision}");
        Publish(key, next.Revision);
        Notify(key, next);
        return new LayerDraftResult(LayerDraftOutcome.Ok, next);
    }

    // ---- 撤销 / 重做 ----

    public LayerDraftResult Undo(LayerDraftKey key) => Move(key, undo: true);

    public LayerDraftResult Redo(LayerDraftKey key) => Move(key, undo: false);

    LayerDraftResult Move(LayerDraftKey key, bool undo)
    {
        ValidateKey(key);
        for (var attempt = 0; attempt < CasRetryLimit; attempt++)
        {
            LayerDraft next;
            lock (_history.Gate)
            {
                var loaded = LoadDraft(key);
                if (loaded.Draft is not { } cur) return new LayerDraftResult(LayerDraftOutcome.NotFound, null);

                // 结构取步内快照；视图标记按 LayerDocOps.OverlayViewFlags 的规则合并：这一步自己改过的标记回拨到目标快照，
                // 没动过的取当前文档（撤销画笔不撤显隐，撤销 AI 编辑会重新显影蒙版）。
                string doc;
                int cursor;
                if (undo)
                {
                    if (cur.Cursor == 0) return new LayerDraftResult(LayerDraftOutcome.NoChange, cur, cur.Revision);
                    var step = cur.Steps[cur.Cursor - 1];
                    doc = LayerDocOps.OverlayViewFlags(step.DocBefore, cur.Doc, step.DocBefore, step.DocAfter);
                    cursor = cur.Cursor - 1;
                }
                else
                {
                    if (cur.Cursor >= cur.Steps.Count) return new LayerDraftResult(LayerDraftOutcome.NoChange, cur, cur.Revision);
                    var step = cur.Steps[cur.Cursor];
                    doc = LayerDocOps.OverlayViewFlags(step.DocAfter, cur.Doc, step.DocBefore, step.DocAfter);
                    cursor = cur.Cursor + 1;
                }

                var now = DateTime.UtcNow;
                var nextDraft = new LayerDraft(key, cur.Revision + 1, doc, cur.Steps, cursor, now);
                // 撞 CAS：别人刚写过，下一轮重读后按最新状态再算一次。
                if (!_store.TrySaveLayerDraft(LayerDraftRows.ToRecord(nextDraft, loaded.Session), cur.Revision))
                    continue;

                // 移动游标只可能让栈变短或不变，淘汰不会触发；仍经 Commit 统一提交，保证栈只有一个写口。
                var committed = _history.Commit(key, cur.Steps, cursor);
                next = nextDraft with { Steps = committed.Steps, Cursor = committed.Cursor };
            }
            PipeLog.Info("LayerDraft", $"{(undo ? "undo" : "redo")} key={Describe(key)} cursor={next.Cursor} rev={next.Revision}");
            Publish(key, next.Revision);
            Notify(key, next);
            return new LayerDraftResult(LayerDraftOutcome.Ok, next);
        }
        var last = LoadDraft(key).Draft;
        PipeLog.Warn("LayerDraft", $"{(undo ? "undo" : "redo")} gave up after {CasRetryLimit} CAS retries key={Describe(key)}");
        return new LayerDraftResult(LayerDraftOutcome.Conflict, null, last?.Revision ?? 0);
    }

    // ---- 视图标记（无损操作） ----

    /// <summary>
    /// 设置图层视图标记（显隐 / 锁定 / 蒙版显影开关）。无损操作：只改当前文档、bump revision、落库、播 SSE，
    /// **不进操作栈、不动游标**（PS 口径：眼睛、锁不进撤销历史；撤销/重做也不拨回它们，见 Move）。
    /// patch 的键是图层 id；图层不在文档里 = InvalidOperationException（路由 400）。
    /// 字段级补丁落在最新文档上，不需要客户端 CAS；写入仍走与 Move 同一套 CAS 重试，不会丢并发写。
    /// </summary>
    public LayerDraftResult SetViewFlags(LayerDraftKey key, IReadOnlyDictionary<string, LayerDocOps.ViewFlagsPatch> patch)
    {
        ValidateKey(key);
        if (patch == null || patch.Count == 0)
            throw new ArgumentException("layers 为空（至少给一个图层的显隐/锁定/蒙版开关）", nameof(patch));

        for (var attempt = 0; attempt < CasRetryLimit; attempt++)
        {
            var loaded = LoadDraft(key);
            if (loaded.Draft is not { } cur) return new LayerDraftResult(LayerDraftOutcome.NotFound, null);

            var next = cur with
            {
                Revision = cur.Revision + 1,
                Doc = LayerDocOps.ApplyViewPatch(cur.Doc, patch),
                UpdatedAt = DateTime.UtcNow,
            };
            if (_store.TrySaveLayerDraft(LayerDraftRows.ToRecord(next, loaded.Session), cur.Revision))
            {
                PipeLog.Info("LayerDraft", $"view key={Describe(key)} layers={patch.Count} rev={next.Revision}");
                Publish(key, next.Revision);
                Notify(key, next);
                return new LayerDraftResult(LayerDraftOutcome.Ok, next);
            }
            // 撞 CAS：别人刚写过，重读后在最新文档上再打一次补丁。
        }
        var last = LoadDraft(key).Draft;
        PipeLog.Warn("LayerDraft", $"view gave up after {CasRetryLimit} CAS retries key={Describe(key)}");
        return new LayerDraftResult(LayerDraftOutcome.Conflict, null, last?.Revision ?? 0);
    }

    /// <summary>
    /// 无步写草稿文档（系统修复，如拆 UI 工作底图自动放回）：transform 基于最新文档算出新文档，bump revision、落库、播 SSE；
    /// 不进操作栈、不动游标（进栈会被撤销再放回成循环，还会截断重做分支），**不通知观察者**。
    /// transform 返回 null = 无需改，不写（返回 NoChange）。reason 只进日志。
    /// </summary>
    public LayerDraftResult WriteDocNoStep(LayerDraftKey key, Func<string, string?> transform, string reason)
    {
        ValidateKey(key);
        if (transform == null) throw new ArgumentNullException(nameof(transform));

        for (var attempt = 0; attempt < CasRetryLimit; attempt++)
        {
            var loaded = LoadDraft(key);
            if (loaded.Draft is not { } cur) return new LayerDraftResult(LayerDraftOutcome.NotFound, null);

            var doc = transform(cur.Doc);
            if (doc == null) return new LayerDraftResult(LayerDraftOutcome.NoChange, cur, cur.Revision);
            ValidateDoc(doc, nameof(transform));

            var next = cur with { Revision = cur.Revision + 1, Doc = doc, UpdatedAt = DateTime.UtcNow };
            if (_store.TrySaveLayerDraft(LayerDraftRows.ToRecord(next, loaded.Session), cur.Revision))
            {
                PipeLog.Info("LayerDraft", $"无步写 {reason} key={Describe(key)} rev={next.Revision}");
                Publish(key, next.Revision);
                return new LayerDraftResult(LayerDraftOutcome.Ok, next);
            }
            // 撞 CAS：重读最新文档后再算一次。
        }
        var last = LoadDraft(key).Draft;
        PipeLog.Warn("LayerDraft", $"无步写 {reason} gave up after {CasRetryLimit} CAS retries key={Describe(key)}");
        return new LayerDraftResult(LayerDraftOutcome.Conflict, null, last?.Revision ?? 0);
    }

    // ---- 会话状态（随草稿正文落库，不进操作栈） ----

    /// <summary>
    /// 写草稿的编辑器会话状态（参考线、参考图叠图等）。语义：独立于操作栈，不 bump revision；
    /// 存储只有 CAS 写口，这里按读到的 revision 重试（会话是最后写入者胜出的视图状态，撞写重取不丢语义）。
    /// sessionJson = null 清空。草稿不存在返回 false。会话随草稿删除（保存/放弃）一并消失。
    /// </summary>
    public bool SetSession(LayerDraftKey key, string? sessionJson)
    {
        ValidateKey(key);
        if (sessionJson != null) ValidateJson(sessionJson, nameof(sessionJson), "会话状态");
        for (var attempt = 0; attempt < CasRetryLimit; attempt++)
        {
            lock (_history.Gate)
            {
                var loaded = LoadDraft(key);
                if (loaded.Draft is not { } cur) return false;
                if (!_store.TrySaveLayerDraft(LayerDraftRows.ToRecord(cur, sessionJson), cur.Revision))
                    continue; // 撞 CAS：重读后再写一次（会话不 bump revision，只重放）
                PipeLog.Info("LayerDraft", $"session key={Describe(key)} bytes={sessionJson?.Length ?? 0}");
                Publish(key, cur.Revision);
                return true;
            }
        }
        PipeLog.Warn("LayerDraft", $"session gave up after {CasRetryLimit} CAS retries key={Describe(key)}");
        return false;
    }

    // ---- 像素块（内容寻址） ----

    /// <summary>
    /// 写一个草稿像素块，返回 16 位十六进制 hash（sha256 前 16 位）。同字节同 hash，已存在则不重写。
    /// 落在 &lt;资产根&gt;/drafts/&lt;screenId&gt;/&lt;hash&gt;.png，不是资产。
    /// </summary>
    public string PutBlob(string screenId, byte[] bytes)
    {
        ValidateScope(screenId);
        if (bytes == null || bytes.Length == 0) throw new ArgumentException("草稿像素块为空", nameof(bytes));

        var hash = HashBytes(bytes);
        var path = Path.Combine(BlobDir(screenId), hash + ".png");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(BlobDir(screenId));
            // 先写临时文件再原子改名，半截写入不会被当成完整块。
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
            PipeLog.Info("LayerDraft", $"blob written screen={screenId} hash={hash} bytes={bytes.Length}");
        }
        _events?.Publish(EventScope, null, screenId);
        return hash;
    }

    /// <summary>读草稿像素块；不存在返回 null。hash 格式非法抛 ArgumentException。</summary>
    public byte[]? GetBlob(string screenId, string hash)
    {
        ValidateScope(screenId);
        if (hash == null || !HashPattern.IsMatch(hash)) throw new ArgumentException("草稿像素块 hash 格式非法", nameof(hash));
        var path = Path.Combine(BlobDir(screenId), hash + ".png");
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>草稿像素块是否已在盘上（只看文件在不在，不读字节；增量恢复 check 用）。</summary>
    public bool HasBlob(string screenId, string hash)
    {
        ValidateScope(screenId);
        if (hash == null || !HashPattern.IsMatch(hash)) throw new ArgumentException("草稿像素块 hash 格式非法", nameof(hash));
        return File.Exists(Path.Combine(BlobDir(screenId), hash + ".png"));
    }

    /// <summary>
    /// 读一条媒体引用的字节（变体 id / /api/gen?id= 资源直链）。
    /// 唯一入口：与生成侧同口径。取不到返回 (null, 中文原因)。
    /// 草稿像素块（draft-blob:）不走这里，由调用方按 <see cref="GetBlob"/> 处理。
    /// </summary>
    internal (byte[]? Bytes, string? Error) LoadReference(string reference)
    {
        var variantId = VariantRefResolver.VariantIdOfRef(reference);
        if (variantId == null)
            return (null, $"媒体引用无效: '{reference}'（需为变体 id 或 /api/gen?id= 直链）");
        try
        {
            var b = _assets.Load(VariantId.Parse(variantId));
            return b == null
                ? ((byte[]?)null, $"变体字节不存在: '{reference}'。对应变体已被清理，请移除该引用。")
                : (b, null);
        }
        catch (FormatException)
        {
            return (null, $"媒体引用无效: '{reference}'");
        }
    }

    // ---- 有没有改动 ----

    /// <summary>
    /// 草稿是否与该版本原样（草稿种子）不同：「有没有改动」的唯一判定（2026-11-16 定稿，不再看撤销栈游标）。
    /// 无损操作（显隐/锁定/蒙版开关）只改文档，同样计入；撤销回到与原样完全一致 = 没改动。
    /// 种子取不到（screen/版本不存在等）按 <see cref="SeedDocOf"/> 的异常如实抛出，不吞。
    /// </summary>
    public bool HasChanges(LayerDraft draft)
    {
        ValidateKey(draft.Key);
        return !LayerDocOps.SameContent(draft.Doc, SeedDocOf(draft.Key));
    }

    // ---- 删 ----

    /// <summary>
    /// 删草稿（保存后丢弃、或用户放弃）。会话随行一并删除。
    /// 像素块回收：被删草稿引用过的 draft-blob 中，凡是同 screen 剩余草稿已无人引用的，删掉其文件（内容寻址，可能跨草稿共用，删前查引用）。
    /// 保存路径下这些像素块已在删草稿前登记为图层资产（ScreenVersionSaver），删文件不丢数据。
    /// </summary>
    public bool Delete(LayerDraftKey key)
    {
        ValidateKey(key);
        bool deleted;
        lock (_history.Gate)
        {
            var dropped = _store.GetLayerDraft(key.ScreenId, key.VersionKey);
            deleted = _store.DeleteLayerDraft(key.ScreenId, key.VersionKey);
            if (!deleted) return false;
            // 像素块候选要算在清栈之前：被删草稿的栈（内存）也可能引用过它们。
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            if (dropped != null) ScanBlobHashes(dropped.Json, candidates);
            foreach (var step in _history.Get(key).Steps)
            {
                ScanBlobHashes(step.DocBefore, candidates);
                ScanBlobHashes(step.DocAfter, candidates);
            }
            _history.Remove(key);
            CollectUnreferencedBlobs(key, candidates);
        }
        PipeLog.Info("LayerDraft", $"deleted key={Describe(key)}");
        _events?.Publish(EventScope, null, key.ScreenId);
        return true;
    }

    // ---- 内部 ----

    /// <summary>锁内读草稿行 → 领域对象 + 会话。行不在 = (null, null)。</summary>
    (LayerDraft? Draft, string? Session) LoadDraft(LayerDraftKey key)
    {
        var row = _store.GetLayerDraft(key.ScreenId, key.VersionKey);
        if (row == null) return (null, null);
        var (docJson, session) = LayerDraftRows.Unwrap(row);
        var stack = _history.Get(key);
        var draft = new LayerDraft(key, row.Revision, docJson, stack.Steps, stack.Cursor,
            DateTime.TryParse(row.UpdatedAt, out var at) ? at.ToUniversalTime() : DateTime.UtcNow);
        return (draft, session);
    }

    /// <summary>
    /// 草稿种子：版本条目自带 layerDoc（图层属于版本）就原样用；没有则代表图做单层「底图」。
    /// 层名「底图」与 LayerDocOps 的底图约定一致；url 为 /api/gen?id= 资源直链。
    /// screen / 版本不存在 = ArgumentException（路由 400）；尺寸优先取版本条目记录，缺失读代表图字节。
    /// </summary>
    string SeedDocOf(LayerDraftKey key)
    {
        if (_store.GetScreen(key.ScreenId) == null)
            throw new ArgumentException($"screen 不存在: {key.ScreenId}", nameof(key));
        var version = _store.GetVersion(key.ScreenId, key.VersionKey)
            ?? throw new ArgumentException($"该 screen 没有版本 {key.VersionKey}（草稿键 versionKey 必须是版本身份）", nameof(key));

        if (!string.IsNullOrWhiteSpace(version.LayerDoc))
        {
            try
            {
                using var probe = JsonDocument.Parse(version.LayerDoc);
                if (probe.RootElement.ValueKind == JsonValueKind.Object) return version.LayerDoc;
            }
            catch (JsonException)
            {
                // 坏 layerDoc 当没有（回落单层种子），不炸读取。
            }
        }

        var representative = version.VariantId;
        var w = version.Width;
        var h = version.Height;
        if (w <= 0 || h <= 0) (w, h) = ReadRepresentativeSize(representative);

        var seed = new JsonObject
        {
            ["canvas"] = new JsonObject { ["w"] = w, ["h"] = h, ["bg"] = null },
            ["layers"] = new JsonArray(new JsonObject
            {
                ["id"] = "L1",
                ["kind"] = "pixel",
                ["name"] = "底图",
                ["url"] = LayerUrlOf(representative),
                ["srcW"] = w,
                ["srcH"] = h,
                ["x"] = 0,
                ["y"] = 0,
                ["w"] = w,
                ["h"] = h,
                ["opacity"] = 1.0,
                ["visible"] = true,
            }),
        };
        return seed.ToJsonString();
    }

    /// <summary>代表图的像素尺寸：经 <see cref="LoadReference"/> 读字节，再经仓库唯一的读尺寸入口 ImageDims 解析文件头。</summary>
    (int W, int H) ReadRepresentativeSize(string reference)
    {
        var (bytes, error) = LoadReference(reference);
        if (bytes == null) throw new InvalidOperationException($"版本代表图读取失败，无法建草稿: {error}");
        var dims = ImageDims.TryRead(bytes)
                   ?? throw new InvalidOperationException($"版本代表图无法解析尺寸: {reference}");
        if (dims.W <= 0 || dims.H <= 0)
            throw new InvalidOperationException($"版本代表图尺寸非法 {dims.W}x{dims.H}: {reference}");
        return (dims.W, dims.H);
    }

    /// <summary>变体 id 的资源直链形态（图层像素 url 的持久化口径，与 ScreenVersionSaver 共用）。</summary>
    internal static string ResourceUrlOf(string variantId) => "/api/gen?id=" + variantId;

    /// <summary>变体 id 形态转资源直链；其余引用（路径）原样。</summary>
    static string LayerUrlOf(string reference)
        => VariantId.TryParse(reference, out _) ? ResourceUrlOf(reference) : reference;

    void Publish(LayerDraftKey key, long rev)
        => _events?.Publish(EventScope, null, key.ScreenId, rev: rev);

    /// <summary>文档写成功后通知观察者。写入已落库，观察者异常只记 ERROR，不让已成功的写入报错。</summary>
    void Notify(LayerDraftKey key, LayerDraft draft)
    {
        if (_writeObserver == null) return;
        try
        {
            _writeObserver.OnDraftWritten(key, draft);
        }
        catch (Exception ex)
        {
            PipeLog.Error("LayerDraft", $"草稿写入观察者失败 key={Describe(key)}", ex);
        }
    }

    string BlobDir(string screenId) => Path.Combine(_assetRoot, "drafts", screenId);

    /// <summary>一段文本里出现的全部 draft-blob 引用 hash 收进 set。</summary>
    static void ScanBlobHashes(string? text, HashSet<string> into)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (Match m in BlobRefPattern.Matches(text))
            into.Add(m.Groups[1].Value);
    }

    /// <summary>
    /// 删像素块：candidates 里凡不再被该 screen 任何剩余草稿引用的，删掉 drafts/&lt;screenId&gt;/&lt;hash&gt;.png。
    /// 只回收被删草稿自己引用过的块（不全盘扫目录）；assetRoot 异常时只记日志不冒险删。
    /// </summary>
    void CollectUnreferencedBlobs(LayerDraftKey key, HashSet<string> candidates)
    {
        if (candidates.Count == 0) return;

        var stillReferenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rest in _store.ListLayerDrafts(key.ScreenId))
            ScanBlobHashes(rest.Json, stillReferenced);

        var dir = BlobDir(key.ScreenId);
        var removed = 0;
        foreach (var hash in candidates)
        {
            if (stillReferenced.Contains(hash)) continue;
            var path = Path.Combine(dir, hash + ".png");
            if (!File.Exists(path)) continue;
            try
            {
                File.Delete(path);
                removed++;
            }
            catch (Exception ex)
            {
                // 回收失败只留痕：多占一点磁盘不影响草稿正确性。
                PipeLog.Warn("LayerDraft", $"回收草稿像素块失败 hash={hash}: {ex.Message}");
            }
        }
        if (removed > 0)
            PipeLog.Info("LayerDraft", $"回收草稿像素块 {removed} 个（同 screen 剩余草稿已无引用） key={Describe(key)}");
    }

    static string HashBytes(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();

    static void ValidateKey(LayerDraftKey key)
    {
        ValidateScope(key.ScreenId);
        if (string.IsNullOrWhiteSpace(key.VersionKey) || key.VersionKey.Length > 256)
            throw new ArgumentException("versionKey 为空或过长", nameof(key));
    }

    static void ValidateScope(string screenId)
    {
        // screenId 进路径，必须是纯标识符，杜绝穿越。
        if (string.IsNullOrWhiteSpace(screenId)) throw new ArgumentException("screenId 为空", nameof(screenId));
        if (!SegmentPattern.IsMatch(screenId)) throw new ArgumentException($"screenId 格式非法: {screenId}", nameof(screenId));
    }

    static void ValidateActor(string actor)
    {
        if (Array.IndexOf(AllowedActors, actor) < 0)
            throw new ArgumentException($"actor 非法（允许 user|agent:builtin|agent:mcp）: {actor}", nameof(actor));
    }

    static void ValidateDoc(string doc, string paramName)
    {
        if (string.IsNullOrWhiteSpace(doc)) throw new ArgumentException("图层文档为空", paramName);
        ValidateJson(doc, paramName, "图层文档");
    }

    static void ValidateJson(string text, string paramName, string what)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"{what}不是合法 JSON: {ex.Message}", paramName);
        }
    }

    static string Describe(LayerDraftKey k) => $"{k.ScreenId}/{k.VersionKey}";
}
