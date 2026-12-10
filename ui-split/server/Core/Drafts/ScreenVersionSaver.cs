using System;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Canvases;

/// <summary>保存被业务拒绝（screen/版本不存在、合成失败等）。Status 即 HTTP 状态。</summary>
public sealed class ScreenVersionSaveException : Exception
{
    public int Status { get; }

    public ScreenVersionSaveException(int status, string message) : base(message)
    {
        Status = status;
    }
}

/// <summary>
/// 保存结果。NoChange = 草稿无任何已应用步骤（与该版原样相同），什么都没落（草稿保留）。
/// VersionKey = 保存出的新版本身份（版本表主键，切版本/草稿键用）；VariantId = 那一版的塌陷图引用（预览/下游取图用，不当身份使）。
/// LayerDocJson = 保存后那一版的图层文档（像素 url 为资源直链形态），供前端保存后切到新版本重开草稿；NoChange 时为 null。
/// </summary>
public sealed record ScreenVersionSaveResult(
    bool NoChange,
    string? VersionKey,
    string? VariantId,
    int RegisteredLayers,
    int ReusedLayers,
    int NewFiles,
    bool DraftDeleted,
    string? LayerDocJson = null);

/// <summary>
/// screen 版本保存唯一入口（施工方案 §3.3，收工/停止与草稿保存路由共用，禁止各写一份保存规则）。
/// 老 CanvasCommandService/ImageVersionSaver 的画布耦合版本随画布通道不移植；ui-split 的版本是 screen 的版本：
/// 一行 VersionRow（合成图 variantId + 整份图层文档 + 尺寸），保存即新增一行并前移当前指针。
///
/// 流程：读草稿（与草稿种子内容相同 = noChange）→ 合成图（给了用给的，否则 <see cref="LayerDocCompositor"/>，不支持的层如实报错）
/// → 草稿里 draft-blob 引用的层与蒙版登记为图层资产（contentId 稳定，同字节内容寻址去重）；已是资产 id 的层原样引用
/// → 合成图登记为成品资产 → 写版本行（新 versionKey，layer_doc = 本次草稿整份文档）→ SetCurrentVersion → 删草稿。
///
/// 版本身份 = 稳定的 versionKey（不是图哈希）：两张同图不同结构的版本必须能同时存在、指针也能分别点中。
/// 失败原则（§20）：任何一步出错都不删草稿、不写版本；已登记的资产文件是内容寻址的孤儿文件，重试会命中去重。
/// </summary>
public sealed class ScreenVersionSaver
{
    const string Module = "VersionSave";
    const string BlobPrefix = LayerDraftService.BlobRefPrefix;
    const string CompositeContentPrefix = "versioncomp-";

    /// <summary>图层里承载像素引用的字段（普通层 url；智能层 sourceUrl；蒙版 maskUrl）。</summary>
    static readonly string[] PixelFields = { "url", "sourceUrl", "maskUrl" };

    static readonly JsonSerializerOptions DocWriteOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly IStudioStore _store;
    readonly LayerDraftService _drafts;
    readonly AssetStore _assets;
    /// <summary>草稿像素块登记为图层资产的唯一实现（与拆 UI 共用，见 <see cref="DraftBlobAssets"/>）。</summary>
    readonly DraftBlobAssets _blobs;

    public ScreenVersionSaver(IStudioStore store, LayerDraftService drafts, AssetStore assets)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _blobs = new DraftBlobAssets(drafts, assets);
    }

    /// <summary>
    /// 保存某一版的草稿（新增一版并前移当前指针）。compositePng 为 null 时由后端合成；非 null 时必须是 PNG 字节（编辑器前端合成的结果）。
    /// </summary>
    /// <exception cref="ScreenVersionSaveException">业务拒绝（带 HTTP 状态）。</exception>
    /// <exception cref="InvalidOperationException">合成器不支持的层、像素缺失、文档结构非法（如实报错，§20）。</exception>
    /// <exception cref="ArgumentException">键或像素引用格式非法。</exception>
    public ScreenVersionSaveResult Save(string screenId, string sourceVersionKey, byte[]? compositePng = null)
    {
        var key = new LayerDraftKey(screenId, sourceVersionKey);
        if (compositePng != null && !IsPng(compositePng))
            throw new ArgumentException("compositePng 不是 PNG 字节");

        var screen = _store.GetScreen(screenId)
                     ?? throw new ScreenVersionSaveException(404, $"screen 不存在: '{screenId}'");

        // 无草稿 / 草稿与该版本原样相同 = 什么都不落（不报错）。判据是文档内容（草稿 vs 种子），不看撤销栈游标。
        var draft = _drafts.Get(key);
        if (draft == null || !_drafts.HasChanges(draft))
        {
            PipeLog.Info(Module, $"noChange screen={screenId} version={sourceVersionKey} (draft identical to seed)");
            return new ScreenVersionSaveResult(true, null, null, 0, 0, 0, false);
        }

        var source = _store.GetVersion(screenId, sourceVersionKey)
                     ?? throw new ScreenVersionSaveException(404,
                         $"该 screen 没有版本 {sourceVersionKey}（草稿键 versionKey 必须是版本身份）");

        var docNode = JsonNode.Parse(draft.Doc) as JsonObject
                      ?? throw new InvalidOperationException("草稿文档不是 JSON 对象");
        var layers = docNode["layers"] as JsonArray
                     ?? throw new InvalidOperationException("草稿文档缺少 layers 数组");
        var canvasSize = ReadCanvasSize(docNode);

        // 1) 合成图（先算、先校验：不支持的层在任何资产落盘之前就报出来，不留孤儿文件）。
        var composite = compositePng ?? LayerDocCompositor.Compose(draft.Doc, new LayerDocCompositor.ComposeOptions
        {
            LoadImage = url => LoadPixels(key, url),
        });
        var compositeContentId = CompositeContentPrefix + screenId;
        RequireSafeSegment(screenId, "screenId");
        RequireSafeSegment(compositeContentId, "compositeContentId");
        var compositeId = VariantIdOf(screenId, compositeContentId, composite);

        // 2) 图层像素：draft-blob 登记为图层资产；已是资产 id 或无像素的层原样保留。
        var registeredLayers = 0;
        var reusedLayers = 0;
        var newFiles = 0;
        foreach (var item in layers)
        {
            if (item is not JsonObject layer)
                throw new InvalidOperationException("草稿 layers 里混进了非对象元素");
            var hadBlob = false;
            foreach (var field in PixelFields)
            {
                if (layer[field] is not JsonValue fv || !fv.TryGetValue<string>(out var reference)) continue;
                if (!reference.StartsWith(BlobPrefix, StringComparison.Ordinal))
                {
                    // 已是资产引用（裸 id 或资源直链）：原样引用，只把持久化形态规范为资源直链；路径类引用保持原样。
                    if (VariantRefResolver.VariantIdOfRef(reference) is { } existingId)
                        layer[field] = JsonValue.Create(LayerDraftService.ResourceUrlOf(existingId));
                    continue;
                }
                hadBlob = true;
                var hash = reference[BlobPrefix.Length..];
                var (variantId, created) = _blobs.RegisterLayerBlob(key, hash);
                if (created) newFiles++;
                layer[field] = JsonValue.Create(LayerDraftService.ResourceUrlOf(variantId));
            }
            if (hadBlob) registeredLayers++;
            else reusedLayers++;
        }

        // 3) 合成图登记为成品资产（内容寻址：同字节 = 同 id，重复保存不重复落文件）。
        var registeredComposite = _assets.SaveContentAddressed(screenId, compositeContentId,
            HashOf(composite), composite, "png", AssetKind.Output);
        if (registeredComposite.ToString() != compositeId)
            throw new InvalidOperationException($"合成图 variantId 预测与登记结果不一致: {compositeId} vs {registeredComposite}");

        // 4) 组装版本行：合成图 + 整份图层文档 + 尺寸（canvas w/h 优先，缺了沿用源版本的记录）。
        var versionKey = NewVersionKey();
        var w = canvasSize.W > 0 ? canvasSize.W : source.Width;
        var h = canvasSize.H > 0 ? canvasSize.H : source.Height;
        var now = DateTime.UtcNow.ToString("o");
        _store.SaveVersion(new Store.VersionRow(screenId, versionKey, compositeId, docNode.ToJsonString(DocWriteOpts), w, h, now));
        if (!_store.SetCurrentVersion(screenId, versionKey, now))
            throw new ScreenVersionSaveException(404, $"screen 不存在: '{screenId}'（写版本指针失败）");

        // 5) 保存成功后删草稿。若保存期间草稿被别人推进过（revision 变了），不删：那些步骤还没落版本。
        var latest = _drafts.Get(key);
        var deleted = false;
        if (latest != null && latest.Revision == draft.Revision)
        {
            deleted = _drafts.Delete(key);
        }
        else if (latest != null)
        {
            PipeLog.Warn(Module, $"草稿保存期间被推进（rev {draft.Revision} → {latest.Revision}），保留草稿 screen={screenId} version={sourceVersionKey}");
        }

        PipeLog.Info(Module,
            $"saved screen={screenId} version={sourceVersionKey} → {versionKey} composite={compositeId} " +
            $"registeredLayers={registeredLayers} reusedLayers={reusedLayers} newFiles={newFiles} draftDeleted={deleted}");
        return new ScreenVersionSaveResult(false, versionKey, compositeId, registeredLayers, reusedLayers, newFiles, deleted,
            docNode.ToJsonString(DocWriteOpts));
    }

    // ---- 内部 ----

    /// <summary>新的版本身份：与图无关、只认这一次保存（时间序 + 随机尾，同毫秒并发也不撞）。</summary>
    static string NewVersionKey()
        => "v" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6];

    /// <summary>合成器的像素取数：draft-blob 去草稿像素块；其余引用（变体 id、/api/gen?id= 直链）经资产库读。
    /// 读不到如实报错，不静默给空层。</summary>
    byte[]? LoadPixels(LayerDraftKey key, string url)
    {
        if (url.StartsWith(BlobPrefix, StringComparison.Ordinal))
            return _blobs.ReadBlob(key, url[BlobPrefix.Length..])
                   ?? throw new InvalidOperationException($"图层像素无法读取: 草稿像素块 {url} 不存在");
        var variantId = VariantRefResolver.VariantIdOfRef(url)
            ?? throw new InvalidOperationException($"图层像素无法读取: '{url}' 不是资产引用");
        var bytes = _assets.Load(VariantId.Parse(variantId));
        return bytes ?? throw new InvalidOperationException($"图层像素无法读取: '{url}'（变体字节缺失）");
    }

    static (int W, int H) ReadCanvasSize(JsonObject doc)
    {
        var canvas = doc["canvas"] as JsonObject;
        var w = canvas?["w"] is JsonValue wv && wv.TryGetValue<double>(out var wd) ? (int)Math.Round(wd) : 0;
        var h = canvas?["h"] is JsonValue hv && hv.TryGetValue<double>(out var hd) ? (int)Math.Round(hd) : 0;
        return (w, h);
    }

    static string VariantIdOf(string screenId, string contentId, byte[] bytes)
        => new VariantId(screenId, contentId, "ref_" + HashOf(bytes), 0, "png").ToString();

    /// <summary>与 AssetStore 内容寻址同口径：sha256 前 16 位小写十六进制。</summary>
    internal static string HashOf(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();

    static bool IsPng(byte[] bytes)
        => bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    static void RequireSafeSegment(string value, string name)
    {
        if (!AssetStore.IsSafePathSegment(value))
            throw new ArgumentException($"{name} 不是安全的单一路径段: {value}", name);
    }
}
