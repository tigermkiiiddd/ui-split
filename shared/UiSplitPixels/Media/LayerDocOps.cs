using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpritePipeline.Core.Media;

/// <summary>
/// 图层文档（版本条目的 layerDoc）的结构变换规则，纯函数：输入文档 JSON、输出文档 JSON。
///
/// **这里是这些规则的唯一实现**（规约 §18）。此前「抠图结果怎么落成智能图层」只写在前端
/// <c>web/src/image/layerDoc.ts</c>，编辑器的会话里调它；拆 UI 流水线在 agent 侧也要同一条规则，
/// 于是规则收归后端 —— 编辑器会话与流水线都调这一份，前端只负责把结果装进撤销栈。
/// 注意收归的是**规则**，不是会话状态：文档与像素、撤销栈仍在编辑器内存里。
/// </summary>
public static class LayerDocOps
{
    static readonly JsonSerializerOptions OutOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ─────────────────────────── 移除拆图 ───────────────────────────

    public sealed record RemoveSplitParams
    {
        /// <summary>修复抹除后的底图 URL；缺省 = 沿用原图层的 url（替换发生在同一层上）。</summary>
        public string? RepairedUrl { get; init; }
        /// <summary>抠图产物 URL（智能图层的显示图）。必填。</summary>
        public string CutoutUrl { get; init; } = "";
        /// <summary>抠图的原生高清图 URL（智能图层的非破坏性源）。缺省 = CutoutUrl。</summary>
        public string? SourceUrl { get; init; }
        public int SrcW { get; init; }
        public int SrcH { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        public double W { get; init; }
        public double H { get; init; }
        public string? SmartName { get; init; }
        public JsonNode? SmartParams { get; init; }
    }

    public sealed record RemoveSplitResult(string DocJson, string SmartLayerId);

    /// <summary>
    /// AI 移除并拆解为智能图层：原地原子更新图层树。
    /// 1) 目标图层换成修复抹除后的干净背景图；蒙版**保留并停用显影**（改过的地方要让人看到，
    ///    蒙版数据还在，可继续当修改范围或重新启用）；
    /// 2) 紧邻其上方插入一个全新的智能图层（kind = "smart"）：url/sourceUrl 指向抠出的透明图，
    ///    srcW/srcH 为原生高清分辨率，x/y/w/h 为物体在画布上的定位矩形；焦点切到新图层。
    /// 目标图层不存在直接报错（不猜、不兜底）。
    /// </summary>
    public static RemoveSplitResult ApplyRemoveSplit(string docJson, string targetLayerId, RemoveSplitParams p)
    {
        if (string.IsNullOrWhiteSpace(targetLayerId))
            throw new InvalidOperationException("targetLayerId 必填");
        if (string.IsNullOrWhiteSpace(p.CutoutUrl))
            throw new InvalidOperationException("cutoutUrl 必填（抠图产物的 URL）");

        var (doc, layers) = ParseDoc(docJson);
        var index = IndexOfLayer(layers, targetLayerId);
        if (index < 0)
            throw new InvalidOperationException($"目标图层 {targetLayerId} 不在文档里");

        var target = (JsonObject)layers[index]!;
        // 已挂蒙版：数据保留、显影停用（否则修好的底图仍被蒙版遮着，人看不到改了什么）。
        if (Bool(target, "hasMask") == true) target["maskDisabled"] = true;
        if (!string.IsNullOrWhiteSpace(p.RepairedUrl)) target["url"] = p.RepairedUrl;
        target["edited"] = true;

        var smartId = NewLayerId(layers);
        var targetName = Str(target, "name") ?? targetLayerId;
        var smart = new JsonObject
        {
            ["id"] = smartId,
            ["kind"] = "smart",
            ["name"] = string.IsNullOrWhiteSpace(p.SmartName) ? $"{targetName} 智能主体" : p.SmartName,
            ["url"] = p.CutoutUrl,
            ["sourceUrl"] = string.IsNullOrWhiteSpace(p.SourceUrl) ? p.CutoutUrl : p.SourceUrl,
            ["srcW"] = p.SrcW,
            ["srcH"] = p.SrcH,
            ["x"] = p.X,
            ["y"] = p.Y,
            ["w"] = p.W,
            ["h"] = p.H,
            ["opacity"] = 1,
            ["visible"] = true,
            ["edited"] = true,
        };
        if (p.SmartParams != null) smart["smartParams"] = p.SmartParams.DeepClone();

        layers.Insert(index + 1, smart);
        doc["selectedId"] = smartId;

        return new RemoveSplitResult(doc.ToJsonString(OutOpts), smartId);
    }

    // ─────────────────────────── 文字图层 ───────────────────────────

    public sealed record TextLayerParams
    {
        /// <summary>按图层 id 更新既有文字层。</summary>
        public string? LayerId { get; init; }
        /// <summary>拆 UI 元素 id：只作为 uiSplit 标记写进图层，不用于查找图层（元素↔图层只认名字，查找在拆 UI 服务里做）。</summary>
        public string? ElementId { get; init; }
        public string? Name { get; init; }
        /// <summary>后端渲染好的文字位图 URL。文字只有一处渲染——前端把它当普通位图层画。</summary>
        public string Url { get; init; } = "";
        public int SrcW { get; init; }
        public int SrcH { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        public double W { get; init; }
        public double H { get; init; }
        /// <summary>文字属性（内容/字体/字号/颜色/描边/粗斜/字距/行距/对齐/不透明度），原样存。</summary>
        public JsonNode? Text { get; init; }
        public int Z { get; init; }
    }

    public sealed record TextLayerResult(string DocJson, string LayerId);

    /// <summary>
    /// 建或改文字图层：文字层 = kind "text" + 一张后端渲染好的位图（url） + 文字属性（text）。
    /// 前端合成只认位图，所以**文字只有后端一处渲染**，人看到的与 agent 对比时看到的必然同一张。
    /// 更新时保留原图层未指定的属性（只覆盖调用方给了的）。
    /// </summary>
    public static TextLayerResult UpsertTextLayer(string docJson, TextLayerParams p)
    {
        if (string.IsNullOrWhiteSpace(p.Url))
            throw new InvalidOperationException("url 必填（后端渲染的文字位图）");

        var (doc, layers) = ParseDoc(docJson);

        var index = -1;
        if (!string.IsNullOrWhiteSpace(p.LayerId))
        {
            index = IndexOfLayer(layers, p.LayerId);
            if (index < 0)
                throw new InvalidOperationException($"文字图层 {p.LayerId} 不在文档里");
        }

        var isNew = index < 0;
        JsonObject layer;
        if (isNew)
        {
            layer = new JsonObject { ["id"] = NewLayerId(layers) };
            index = layers.Count;
        }
        else
        {
            layer = (JsonObject)layers[index]!;
        }

        layer["kind"] = "text";
        if (!string.IsNullOrWhiteSpace(p.Name)) layer["name"] = p.Name;
        else if (isNew) layer["name"] = "文字";
        layer["url"] = p.Url;
        layer["srcW"] = p.SrcW;
        layer["srcH"] = p.SrcH;
        layer["x"] = p.X;
        layer["y"] = p.Y;
        layer["w"] = p.W;
        layer["h"] = p.H;
        if (isNew)
        {
            layer["opacity"] = 1;
            layer["visible"] = true;
        }
        layer["edited"] = true;
        if (p.Text != null) layer["text"] = p.Text.DeepClone();
        if (!string.IsNullOrWhiteSpace(p.ElementId))
            layer["uiSplit"] = new JsonObject { ["elementId"] = p.ElementId, ["z"] = p.Z };

        if (isNew) layers.Insert(index, layer);
        doc["selectedId"] = Str(layer, "id");

        return new TextLayerResult(doc.ToJsonString(OutOpts), Str(layer, "id")!);
    }

    // ─────────────────────────── 换指定层的像素（拆 UI 流水线：去字、整体提取换底） ───────────────────────────

    /// <summary>
    /// 把指定图层的像素换成新 URL（url / sourceUrl），几何与尺寸不动（底图贴回与整图替换都是同尺寸）。
    /// 按图层 id 定位，不按名字猜；找不到直接报错（不猜、不兜底）。
    /// </summary>
    public static string ReplaceLayerUrl(string docJson, string layerId, string url)
    {
        if (string.IsNullOrWhiteSpace(layerId))
            throw new InvalidOperationException("layerId 必填");
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("url 必填（新像素的 URL）");

        var (doc, layers) = ParseDoc(docJson);
        var index = IndexOfLayer(layers, layerId);
        if (index < 0)
            throw new InvalidOperationException($"图层 {layerId} 不在文档里，无法换像素");

        var layer = (JsonObject)layers[index]!;
        layer["url"] = url;
        layer["sourceUrl"] = url;
        return doc.ToJsonString(OutOpts);
    }

    /// <summary>
    /// 撤下指定图层（按 id 定位，找不到直接报错）。拆 UI 重抠已采用元素时用它撤旧智能图层。
    /// 锁定层（locked = true）拒绝删除：锁定只管「不能删、不能挪」，像素编辑不受锁定影响。
    /// 这是「删图层」的唯一闸门（§18）：编辑器与拆 UI 流水线都经这里删层，不另写判定。
    /// </summary>
    public static string RemoveLayer(string docJson, string layerId)
    {
        if (string.IsNullOrWhiteSpace(layerId))
            throw new InvalidOperationException("layerId 必填");
        var (doc, layers) = ParseDoc(docJson);
        var index = IndexOfLayer(layers, layerId);
        if (index < 0)
            throw new InvalidOperationException($"图层 {layerId} 不在文档里，无法撤下");
        var layer = (JsonObject)layers[index]!;
        if (Bool(layer, "locked") == true)
            throw new InvalidOperationException($"图层「{Str(layer, "name") ?? layerId}」已锁定，先解锁再删除");
        layers.RemoveAt(index);
        return doc.ToJsonString(OutOpts);
    }

    /// <summary>拆 UI：最下面、锁定的「原图」层标记（像素不被拆 UI 任何操作改动）。</summary>
    public const string RoleSplitOriginal = "split-original";

    /// <summary>拆 UI：「工作底图」层标记（挖空、贴回、换底都只作用在它上面）。</summary>
    public const string RoleSplitWorkingBase = "split-working-base";

    /// <summary>拆 UI 保留图层名：原图（锁定底层）与工作底图。元素名不得占用（图层按名字对应元素）。</summary>
    public const string SplitOriginalLayerName = "原图";
    public const string SplitWorkingBaseLayerName = "工作底图";

    /// <summary>
    /// 开工复制底图（拆 UI）：baseLayerId 那层复制出一份「工作底图」（新 id、像素引用相同、放在原层的位置），
    /// 原层改名「原图」、锁定、打 split-original 标记，移到图层栈最下面。原层 visible 不动（不隐藏）。
    /// 工作底图同样默认锁定（防误删：锁定 = 不能删、不能挪，但挖空/贴回/换底等像素编辑照常生效）。
    /// 找不到 baseLayerId 直接报错。调用方须先确认文档里还没有 split-original 标记（不重复复制）。
    /// </summary>
    public static string SplitBaseSetup(string docJson, string baseLayerId)
    {
        if (string.IsNullOrWhiteSpace(baseLayerId))
            throw new InvalidOperationException("baseLayerId 必填");
        var (doc, layers) = ParseDoc(docJson);
        var index = IndexOfLayer(layers, baseLayerId);
        if (index < 0)
            throw new InvalidOperationException($"底图层 {baseLayerId} 不在文档里，无法开工复制底图");

        var original = (JsonObject)layers[index]!;
        var working = (JsonObject)original.DeepClone();
        working["id"] = NewLayerId(layers);
        working["name"] = SplitWorkingBaseLayerName;
        working["role"] = RoleSplitWorkingBase;
        working["locked"] = true;

        original["name"] = SplitOriginalLayerName;
        original["locked"] = true;
        original["role"] = RoleSplitOriginal;

        layers.RemoveAt(index);            // original 从数组摘下（之后可重新挂上）
        layers.Insert(index, working);     // 工作底图占原层的位置
        layers.Insert(0, original);        // 原图移到最下面
        return doc.ToJsonString(OutOpts);
    }

    /// <summary>按图层标记 role 找层 id（文档里第一个命中；没有返回 null）。</summary>
    public static string? IdOfRole(string docJson, string role)
    {
        var (_, layers) = ParseDoc(docJson);
        foreach (var item in layers)
            if (item is JsonObject o && Str(o, "role") == role)
                return Str(o, "id");
        return null;
    }

    /// <summary>文档里有没有拆 UI 原图层（开工过的文档才有；撤销到开工前就没有了）。</summary>
    public static bool HasSplitOriginal(string docJson) => IdOfRole(docJson, RoleSplitOriginal) != null;

    /// <summary>工作底图层的快照：层 id、层 JSON 原文（与文档里同口径序列化）、它在图层数组里的下标。</summary>
    public sealed record WorkingBaseSnapshot(string Id, string LayerJson, int Index);

    /// <summary>取文档里工作底图层的快照（按 role 找）；没有 = null。拆 UI 备份与放回都以它为单源。</summary>
    public static WorkingBaseSnapshot? WorkingBaseSnapshotOf(string docJson)
    {
        var (_, layers) = ParseDoc(docJson);
        for (var i = 0; i < layers.Count; i++)
            if (layers[i] is JsonObject o && Str(o, "role") == RoleSplitWorkingBase)
                return new WorkingBaseSnapshot(Str(o, "id") ?? "", o.ToJsonString(OutOpts), i);
        return null;
    }

    /// <summary>
    /// 放回工作底图（拆 UI 自动放回）：把备份层（layerJson，角色必须是 split-working-base）无步地插回文档。
    /// 位置 = recordedIndex，但不低于原图层之上（原图恒在最下面，工作底图只能压在它上面），越界夹回。
    /// 备份的层 id 若已被别的层占用（删层后 id 会被新层复用），分配新 id；返回的 DocJson 里该层的 id 即 LayerId，
    /// 调用方据此更新作业的底图层指针。没有原图层 = 报错（只有开工过的文档才放回）。
    /// </summary>
    public static (string DocJson, string LayerId) RestoreWorkingBase(string docJson, string layerJson, int recordedIndex)
    {
        if (string.IsNullOrWhiteSpace(layerJson))
            throw new InvalidOperationException("工作底图备份为空，无法放回");
        var (doc, layers) = ParseDoc(docJson);
        var originalIndex = -1;
        for (var i = 0; i < layers.Count; i++)
            if (layers[i] is JsonObject o && Str(o, "role") == RoleSplitOriginal) { originalIndex = i; break; }
        if (originalIndex < 0)
            throw new InvalidOperationException("文档里没有拆 UI 原图层，不放回工作底图（只有开工过的文档才有）");

        JsonNode? node;
        try { node = JsonNode.Parse(layerJson); }
        catch (JsonException ex) { throw new InvalidOperationException($"工作底图备份不是合法 JSON: {ex.Message}"); }
        if (node is not JsonObject layer)
            throw new InvalidOperationException("工作底图备份必须是 JSON 对象");
        if (Str(layer, "role") != RoleSplitWorkingBase)
            throw new InvalidOperationException("备份层不是工作底图（角色不符），拒绝放回");

        var id = Str(layer, "id");
        if (string.IsNullOrWhiteSpace(id) || IndexOfLayer(layers, id) >= 0)
        {
            id = NewLayerId(layers);
            layer["id"] = id;
        }
        var insertAt = Math.Clamp(recordedIndex, originalIndex + 1, layers.Count);
        layers.Insert(insertAt, layer);
        return (doc.ToJsonString(OutOpts), id);
    }

    // ─────────────────────────── 视图标记（无损操作，不进撤销栈） ───────────────────────────

    /// <summary>
    /// 视图标记的唯一清单（规约 §18 单源）：显隐（visible）、锁定（locked）、蒙版显影开关（maskDisabled）。
    /// 这三个标记是「无损操作」：改它们不产生撤销步，撤销/重做也不把它们拨回去（PS 口径：撤销画笔不撤显隐）。
    /// 前端镜像 <c>web/src/image/layerDoc.ts</c> 的 VIEW_FLAG_KEYS，两边同一清单。
    /// </summary>
    public static readonly string[] ViewFlagKeys = { "visible", "locked", "maskDisabled" };

    /// <summary>一层的视图标记补丁：null = 不动该项。</summary>
    public sealed record ViewFlagsPatch(bool? Visible = null, bool? Locked = null, bool? MaskDisabled = null);

    /// <summary>
    /// 撤销/重做落地的视图标记合并（唯一实现，前端镜像 <c>web/src/image/layerDoc.ts</c> 的 overlayViewFlags）。
    /// - targetJson：撤销/重做要落的文档（撤销 = 步的 DocBefore，重做 = 步的 DocAfter）；结构整份取它；
    /// - currentJson：当前文档，视图标记的来源；
    /// - stepBeforeJson / stepAfterJson：被撤销/重做的那一步的两份快照。
    /// 规则（逐层、逐个标记）：**这一步自己改过**该层该标记（两份快照不一致）→ 取目标文档的值（撤销它 = 回到它改之前的值）；
    /// **这一步没动**该标记 → 取当前文档的值（撤销笔刷不撤显隐、锁定）。只在 target 里的图层保留自己的标记；
    /// 当前文档里没有某键 = 与前端 undefined 同口径 = 从目标上删键。没有任何变化时原样返回 targetJson。
    /// </summary>
    public static string OverlayViewFlags(string targetJson, string currentJson, string stepBeforeJson, string stepAfterJson)
    {
        var (target, targetLayers) = ParseDoc(targetJson);
        var current = IndexLayers(currentJson);
        var before = IndexLayers(stepBeforeJson);
        var after = IndexLayers(stepAfterJson);

        var changed = false;
        foreach (var item in targetLayers)
        {
            if (item is not JsonObject layer || Str(layer, "id") is not { } id) continue;
            if (!current.TryGetValue(id, out var src)) continue;
            before.TryGetValue(id, out var beforeLayer);
            after.TryGetValue(id, out var afterLayer);
            foreach (var key in ViewFlagKeys)
            {
                if (FlagJsonOf(beforeLayer, key) != FlagJsonOf(afterLayer, key)) continue; // 这一步自己改过：保留目标的值
                changed |= CopyViewFlag(src, layer, key);
            }
        }
        return changed ? target.ToJsonString(OutOpts) : targetJson;
    }

    /// <summary>
    /// 用新层替换旧层（拆 UI 重抠：旧智能层换成刚落的那层）。替换是**编辑**不是删除：新层落到旧层原来的位置，
    /// 视图标记（显隐 / 锁定 / 蒙版开关）从旧层搬到新层（旧层锁定 → 新层也锁定）。
    /// **不经 RemoveLayer**：锁定层照样能被替换；RemoveLayer 仍是唯一的删除闸门。
    /// 旧层或新层不在文档里直接报错（不猜、不兜底）。
    /// </summary>
    public static string ReplaceLayer(string docJson, string oldLayerId, string newLayerId)
    {
        if (string.IsNullOrWhiteSpace(oldLayerId) || string.IsNullOrWhiteSpace(newLayerId))
            throw new InvalidOperationException("替换图层的新旧 id 都必填");
        if (oldLayerId == newLayerId)
            throw new InvalidOperationException($"替换的新旧图层是同一层 {oldLayerId}");
        var (doc, layers) = ParseDoc(docJson);
        var oldIndex = IndexOfLayer(layers, oldLayerId);
        if (oldIndex < 0)
            throw new InvalidOperationException($"被替换的图层 {oldLayerId} 不在文档里");
        var newIndex = IndexOfLayer(layers, newLayerId);
        if (newIndex < 0)
            throw new InvalidOperationException($"替换用的新图层 {newLayerId} 不在文档里");

        var old = (JsonObject)layers[oldIndex]!;
        var fresh = (JsonObject)layers[newIndex]!;
        foreach (var key in ViewFlagKeys)
            CopyViewFlag(old, fresh, key);

        // 先摘旧层，再把新层挪到旧层原先的位置（每次摘除都会挪动下标，逐步换算）。
        layers.RemoveAt(oldIndex);
        var freshAfterRemove = newIndex > oldIndex ? newIndex - 1 : newIndex;
        layers.RemoveAt(freshAfterRemove);
        var slot = oldIndex > freshAfterRemove ? oldIndex - 1 : oldIndex;
        layers.Insert(slot, fresh);
        return doc.ToJsonString(OutOpts);
    }

    /// <summary>
    /// 按补丁设置视图标记：patch 的键是图层 id，值里非 null 的项写入。图层不在文档里 = 报错（不猜、不兜底）。
    /// 只改视图标记，其它字段一概不碰。
    /// </summary>
    public static string ApplyViewPatch(string docJson, IReadOnlyDictionary<string, ViewFlagsPatch> patch)
    {
        var (doc, layers) = ParseDoc(docJson);
        foreach (var (id, p) in patch)
        {
            var index = IndexOfLayer(layers, id);
            if (index < 0)
                throw new InvalidOperationException($"图层 {id} 不在文档里，无法设置显隐/锁定/蒙版开关");
            var layer = (JsonObject)layers[index]!;
            if (p.Visible is { } visible) layer["visible"] = visible;
            if (p.Locked is { } locked) layer["locked"] = locked;
            if (p.MaskDisabled is { } maskDisabled) layer["maskDisabled"] = maskDisabled;
        }
        return doc.ToJsonString(OutOpts);
    }

    /// <summary>
    /// 视图标记缺键时的默认值（与 <see cref="ViewFlagKeys"/> 同序的语义）：显隐缺 = 可见，锁定/蒙版开关缺 = 否。
    /// 与后端读端口径一致（<c>LayerDocReader</c> 的 visible 缺省 = 可见、<c>LayerDocCompositor</c> 同）。
    /// </summary>
    static bool ViewFlagDefault(string key) => key == "visible";

    /// <summary>
    /// 两份图层文档内容是否相同（草稿「有没有改动」的唯一判据，草稿 vs 种子）。规则：
    /// - 对象按键集合比较（与键顺序无关）；数组按顺序；数字按数值相等（1 与 1.0 相同）；字符串/布尔/null 原样；
    /// - 图层里视图标记缺键按默认值看待（<see cref="ViewFlagDefault"/>），所以「眼睛关了又开」回到原样仍算没改动；
    /// - 其它任何字段差异都算不同（不做容错）。
    /// 文档不是合法 JSON 抛 InvalidOperationException（与 ParseDoc 同口径）。
    /// </summary>
    public static bool SameContent(string docA, string docB)
        => SameNode(CanonicalForCompare(docA), CanonicalForCompare(docB));

    static JsonNode? CanonicalForCompare(string docJson)
    {
        if (string.IsNullOrWhiteSpace(docJson))
            throw new InvalidOperationException("图层文档为空");
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(docJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"图层文档不是合法 JSON: {ex.Message}");
        }
        if (node is JsonObject doc && doc["layers"] is JsonArray layers)
        {
            foreach (var item in layers)
            {
                if (item is not JsonObject layer) continue;
                foreach (var key in ViewFlagKeys)
                    if (!layer.ContainsKey(key)) layer[key] = JsonValue.Create(ViewFlagDefault(key));
            }
        }
        return node;
    }

    static bool SameNode(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        switch (a)
        {
            case JsonObject oa when b is JsonObject ob:
                if (oa.Count != ob.Count) return false;
                foreach (var (key, va) in oa)
                {
                    if (!ob.TryGetPropertyValue(key, out var vb)) return false;
                    if (!SameNode(va, vb)) return false;
                }
                return true;
            case JsonArray aa when b is JsonArray ab:
                if (aa.Count != ab.Count) return false;
                for (var i = 0; i < aa.Count; i++)
                    if (!SameNode(aa[i], ab[i])) return false;
                return true;
            case JsonValue va when b is JsonValue vb:
                return SameScalar(va, vb);
            default:
                return false;
        }
    }

    static bool SameScalar(JsonValue a, JsonValue b)
    {
        var ta = a.ToJsonString();
        var tb = b.ToJsonString();
        if (ta == tb) return true;
        // 数字按数值比较（1 与 1.0）；带引号的字符串不会被当成数字。
        return decimal.TryParse(ta, NumberStyles.Float, CultureInfo.InvariantCulture, out var da)
               && decimal.TryParse(tb, NumberStyles.Float, CultureInfo.InvariantCulture, out var db)
               && da == db;
    }

    /// <summary>把 from 的某个视图标记搬到 to（缺失则删）；返回 to 是否真的变了。</summary>
    static bool CopyViewFlag(JsonObject from, JsonObject to, string key)
    {
        var before = to[key]?.ToJsonString();
        if (from[key] is { } v)
        {
            var next = v.ToJsonString();
            if (before == next) return false;
            to[key] = v.DeepClone();
            return true;
        }
        if (before == null) return false;
        to.Remove(key);
        return true;
    }

    // ─────────────────────────── 内部工具 ───────────────────────────

    static (JsonObject Doc, JsonArray Layers) ParseDoc(string docJson)
    {
        if (string.IsNullOrWhiteSpace(docJson))
            throw new InvalidOperationException("图层文档为空");
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(docJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"图层文档不是合法 JSON: {ex.Message}");
        }
        if (node is not JsonObject doc)
            throw new InvalidOperationException("图层文档必须是 JSON 对象");
        if (doc["layers"] is not JsonArray layers)
            throw new InvalidOperationException("图层文档缺少 layers 数组");
        return (doc, layers);
    }

    /// <summary>文档 → 图层 id 到图层对象的索引（只读用；对象仍属于它自己的解析树）。</summary>
    static Dictionary<string, JsonObject> IndexLayers(string docJson)
    {
        var (_, layers) = ParseDoc(docJson);
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in layers)
            if (item is JsonObject o && Str(o, "id") is { } id)
                map[id] = o;
        return map;
    }

    /// <summary>某层某视图标记的 JSON 取值（缺键 / 层缺失 = null）；用于判断一步是否改过该标记。</summary>
    static string? FlagJsonOf(JsonObject? layer, string key) => layer?[key]?.ToJsonString();

    static int IndexOfLayer(JsonArray layers, string id)
    {
        for (var i = 0; i < layers.Count; i++)
            if (layers[i] is JsonObject o && Str(o, "id") == id)
                return i;
        return -1;
    }

    /// <summary>文档内唯一的图层 id（L1、L2…；与前端 newLayerId 同形状，便于两边互认）。</summary>
    static string NewLayerId(JsonArray layers)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in layers)
            if (item is JsonObject o && Str(o, "id") is { } id)
                used.Add(id);
        for (var i = 1; i < 10000; i++)
        {
            var id = "L" + i;
            if (!used.Contains(id)) return id;
        }
        return "L" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    static string? Str(JsonObject? o, string name)
        => o?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static bool? Bool(JsonObject o, string name)
        => o[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
}
