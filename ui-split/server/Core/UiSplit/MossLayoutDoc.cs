using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SpritePipeline.Core.UiSplit;

/// <summary>左上原点绝对像素矩形（MOSS 结构化版面与语义化变换引擎的统一几何模型）。</summary>
public sealed record LayoutRect(int X, int Y, int W, int H)
{
    [JsonIgnore]
    public int Right => X + W;

    [JsonIgnore]
    public int Bottom => Y + H;
}

/// <summary>MOSS 版面整图摘要（编辑器/落库结构化模型）。</summary>
public sealed record MossLayoutSummary(
    string Caption = "",
    IReadOnlyList<string>? Meta = null,
    string? Canvas = null,
    IReadOnlyList<string>? Palette = null);

/// <summary>
/// MOSS 版面条目（强类型结构化模型）。
/// 编辑器与内部结构字段（id/note/size/font/role/shape/frame/camera/bubble/character/characterTag）仅存于此，
/// 由 <see cref="SpritePipeline.Core.Providers.MossLayoutTranslator.ToModelJson"/> 翻译并在白名单出口剥离。
/// </summary>
public sealed record MossLayoutItem(
    string Id,
    string Label,
    string Caption,
    LayoutRect Rect,
    string? Text = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? Palette = null,
    string? Note = null,
    int? Size = null,
    string? Font = null,
    string? Role = null,
    string? Shape = null,
    string? Frame = null,
    string? Camera = null,
    string? Bubble = null,
    string? Character = null,
    string? CharacterTag = null);

/// <summary>增量补丁：修改画布尺寸。</summary>
public sealed record LayoutCanvasPatch(int Width, int Height);

/// <summary>增量补丁：局部合并更新 summary（null 字段保持原值）。</summary>
public sealed record LayoutSummaryPatch(
    string? Caption = null,
    IReadOnlyList<string>? Meta = null,
    string? Canvas = null,
    IReadOnlyList<string>? Palette = null);

/// <summary>增量补丁：按 id 局部更新条目字段（null 字段保持原值；可选字符串字段传空串可清空为 null）。</summary>
public sealed record LayoutItemUpdate(
    string Id,
    string? Label = null,
    string? Caption = null,
    LayoutRect? Rect = null,
    string? Text = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? Palette = null,
    string? Note = null,
    int? Size = null,
    string? Font = null,
    string? Role = null,
    string? Shape = null,
    string? Frame = null,
    string? Camera = null,
    string? Bubble = null,
    string? Character = null,
    string? CharacterTag = null);

/// <summary>增量补丁：按 id 对条目执行语义化几何变换。</summary>
public sealed record LayoutItemMove(
    string Id,
    BoxTransform Transform);

/// <summary>
/// MOSS 版面强类型增量修改集（供 <see cref="MossLayoutDoc.ApplyPatch"/> 与 UiSplitService.PatchLayout 复用）。
/// 固定应用顺序：Canvas → Summary/Style/Vertical/Characters → Remove → Add → Update → Move → Reorder → NormalizeAndValidate。
/// </summary>
public sealed record LayoutPatchOps(
    IReadOnlyList<MossLayoutItem>? Add = null,
    IReadOnlyList<LayoutItemUpdate>? Update = null,
    IReadOnlyList<LayoutItemMove>? Move = null,
    IReadOnlyList<string>? Remove = null,
    IReadOnlyList<string>? Reorder = null,
    LayoutCanvasPatch? Canvas = null,
    LayoutSummaryPatch? Summary = null,
    string? Style = null,
    bool? Vertical = null,
    IReadOnlyList<string>? Characters = null);

/// <summary>单条元素的变更前后记录（供补丁摘要与日志展示）。</summary>
public sealed record LayoutItemChange(
    string Id,
    string Action,
    LayoutRect? BeforeRect,
    LayoutRect? AfterRect,
    string? Detail = null);

/// <summary><see cref="MossLayoutDoc.ApplyPatch"/> 的纯函数结果：新文档 + 变更前后摘要。</summary>
public sealed record LayoutPatchResult(
    MossLayoutDoc Doc,
    int BeforeWidth,
    int BeforeHeight,
    int AfterWidth,
    int AfterHeight,
    int BeforeItemCount,
    int AfterItemCount,
    IReadOnlyList<LayoutItemChange> Changes,
    IReadOnlyList<string> DocChanges,
    string SummaryText);

/// <summary>
/// MOSS 结构化版面文档（唯一权威内存与落库模型）。
/// 序列化统一走 camelCase + <see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/>，不转义中文。
/// 模型输入形态（中心原点 yxyx + 白名单 6 键）由 <see cref="SpritePipeline.Core.Providers.MossLayoutTranslator.ToModelJson"/> 单一机械翻译产出。
/// </summary>
public sealed record MossLayoutDoc(
    int Width,
    int Height,
    MossLayoutSummary Summary,
    IReadOnlyList<MossLayoutItem> Items,
    string? Style = null,
    bool? Vertical = null,
    IReadOnlyList<string>? Characters = null)
{
    /// <summary>合法的 MOSS item label 白名单。</summary>
    public static readonly IReadOnlySet<string> ValidLabels =
        new HashSet<string>(StringComparer.Ordinal) { "object", "character", "text" };

    /// <summary>结构化版面的统一 JSON 序列化口径（camelCase，中文直出，省略 null 字段，单行紧凑）。</summary>
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>空版面（尚未设置任何条目）。</summary>
    public static MossLayoutDoc Empty(int width = 0, int height = 0) =>
        new(width, height, new MossLayoutSummary(), Array.Empty<MossLayoutItem>());

    /// <summary>
    /// 规范化并校验版面：
    /// 1. width/height 不能为负；
    /// 2. 显式 id 查重（重复明确报错），缺 id 的条目自动分配稳定唯一 <c>m01</c>/<c>m02</c>…；
    /// 3. 校验 <c>label</c> 合法性（object | character | text）；
    /// 4. <c>label=="text"</c> 必带非空 <c>text</c>；
    /// 5. 每条 <c>rect</c> 必存在且 <c>W &gt; 0 &amp;&amp; H &gt; 0</c>。
    /// </summary>
    public static MossLayoutDoc NormalizeAndValidate(MossLayoutDoc doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        if (doc.Width < 0 || doc.Height < 0)
            throw new InvalidOperationException($"画布尺寸不能为负：收到 {doc.Width}x{doc.Height}");

        var rawSummary = doc.Summary ?? new MossLayoutSummary();
        var summary = rawSummary with { Caption = rawSummary.Caption ?? "" };

        var rawItems = doc.Items ?? Array.Empty<MossLayoutItem>();

        // 第一遍：收集显式 id 并检测重复，避免后续自动编号与已有显式 id 撞车
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rawItems.Count; i++)
        {
            var it = rawItems[i]
                ?? throw new InvalidOperationException($"items[{i}] 不能为 null");
            if (string.IsNullOrWhiteSpace(it.Id)) continue;
            var trimmedId = it.Id.Trim();
            if (!usedIds.Add(trimmedId))
                throw new InvalidOperationException(
                    $"重复的 item id: '{trimmedId}'（位于 items[{i}]，版面内每条元素 id 必须唯一）");
        }

        // 第二遍：自动分配缺失 id（m01/m02…）并逐条校验字段
        var nextSeq = 1;
        var normalized = new List<MossLayoutItem>(rawItems.Count);
        for (var i = 0; i < rawItems.Count; i++)
        {
            var it = rawItems[i]!;
            string id;
            if (string.IsNullOrWhiteSpace(it.Id))
            {
                id = NextAutoId(usedIds, ref nextSeq);
            }
            else
            {
                id = it.Id.Trim();
            }

            var tag = $"items[{i}]（id={id}）";
            var label = it.Label?.Trim() ?? "";
            if (!ValidLabels.Contains(label))
                throw new InvalidOperationException(
                    $"{tag} 的 label 非法：收到 '{it.Label}'（只允许 object | character | text）");

            if (label == "text" && string.IsNullOrEmpty(it.Text))
                throw new InvalidOperationException(
                    $"{tag} 是 text 类，必须带非空 text（要渲染的逐字原文）");

            if (it.Rect == null)
                throw new InvalidOperationException($"{tag} 缺少 rect（{{x,y,w,h}}）");

            if (it.Rect.W <= 0 || it.Rect.H <= 0)
                throw new InvalidOperationException(
                    $"{tag} 的 rect 宽高必须大于 0，收到 ({it.Rect.X},{it.Rect.Y}) {it.Rect.W}x{it.Rect.H}");

            normalized.Add(it with
            {
                Id = id,
                Label = label,
                Caption = it.Caption ?? "",
            });
        }

        return doc with
        {
            Summary = summary,
            Items = normalized,
        };
    }

    /// <summary>
    /// 判定 JSON 节点是否是合法的 <see cref="MossLayoutDoc"/>。合法返回 null；否则返回精确错误句。
    /// </summary>
    public static string? ProblemOf(JsonNode? node)
    {
        if (node is not JsonObject obj)
            return $"版面必须是 JSON 对象（MossLayoutDoc），收到{Shape(node)}";

        if (obj["width"] is { } wNode && (!TryExactInt(wNode, out var w) || w < 0))
            return $"width 必须是非负整数，收到{Shape(wNode)}";
        if (obj["height"] is { } hNode && (!TryExactInt(hNode, out var h) || h < 0))
            return $"height 必须是非负整数，收到{Shape(hNode)}";

        if (obj["summary"] is not JsonObject)
            return "缺 summary 对象（MossLayoutDoc 需要 summary:{caption,...}）";
        if (obj["items"] is not JsonArray items)
            return "缺 items 数组（MossLayoutDoc 需要 items:[...]）";

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject it)
                return $"items[{i}] 必须是对象，收到{Shape(items[i])}";

            if (it["id"] is { } idNode)
            {
                if (idNode is not JsonValue iv || !iv.TryGetValue<string>(out var idStr))
                    return $"items[{i}].id 必须是字符串，收到{Shape(idNode)}";
                if (!string.IsNullOrWhiteSpace(idStr))
                {
                    var trimmedId = idStr.Trim();
                    if (!seenIds.Add(trimmedId))
                        return $"重复的 item id: '{trimmedId}'（位于 items[{i}]）";
                }
            }

            if (it["label"] is not JsonValue lv || !lv.TryGetValue<string>(out var labelStr)
                || !ValidLabels.Contains(labelStr.Trim()))
            {
                return $"items[{i}].label 必须是 object | character | text，收到{Shape(it["label"])}";
            }

            if (labelStr.Trim() == "text")
            {
                if (it["text"] is not JsonValue tv || !tv.TryGetValue<string>(out var textStr)
                    || string.IsNullOrEmpty(textStr))
                {
                    return $"items[{i}] 是 text 类，必须带非空 text（要渲染的逐字原文）";
                }
            }

            if (it["rect"] is not JsonObject rectObj)
                return $"items[{i}].rect 必须是 {{x,y,w,h}} 对象，收到{Shape(it["rect"])}";

            if (!TryExactInt(rectObj["x"], out _)
                || !TryExactInt(rectObj["y"], out _)
                || !TryExactInt(rectObj["w"], out var rw)
                || !TryExactInt(rectObj["h"], out var rh))
            {
                return $"items[{i}].rect 的 x/y/w/h 必须是有限整数，收到{Shape(rectObj)}";
            }

            if (rw <= 0 || rh <= 0)
                return $"items[{i}].rect 宽高必须大于 0，收到 {rw}x{rh}";
        }

        return null;
    }

    /// <summary>
    /// 解析版面 JSON。空串/空白返回 <see cref="Empty()"/>；不合法直接抛 <see cref="InvalidOperationException"/>（绝不静默兜空）。
    /// 读取后自动经过 <see cref="NormalizeAndValidate"/> 补齐缺省 id 并校验。
    /// </summary>
    public static MossLayoutDoc Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Empty();

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"界面版面不是合法 JSON：{ex.Message}", ex);
        }

        var problem = ProblemOf(node);
        if (problem != null)
            throw new InvalidOperationException($"界面版面不合法：{problem}");

        MossLayoutDoc? doc;
        try
        {
            doc = node!.Deserialize<MossLayoutDoc>(JsonOpts);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"界面版面反序列化失败：{ex.Message}", ex);
        }

        if (doc == null)
            throw new InvalidOperationException("界面版面反序列化为空");

        return NormalizeAndValidate(doc);
    }

    /// <summary>序列化为 camelCase 紧凑单行 JSON（中文直出，不转义 \uXXXX）。</summary>
    public static string Serialize(MossLayoutDoc doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return JsonSerializer.Serialize(doc, JsonOpts);
    }

    /// <summary>
    /// 对版面应用强类型增量修改（纯函数，不改原对象），内调 <see cref="BoxTransformOps.Apply"/>，
    /// 返回规范化后的新文档与变更前后摘要（供 UiSplitService.PatchLayout 直接调用）。
    /// </summary>
    public static LayoutPatchResult ApplyPatch(MossLayoutDoc doc, LayoutPatchOps ops)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(ops);

        var baseDoc = NormalizeAndValidate(doc);
        var beforeW = baseDoc.Width;
        var beforeH = baseDoc.Height;
        var beforeCount = baseDoc.Items.Count;

        var width = baseDoc.Width;
        var height = baseDoc.Height;
        var summary = baseDoc.Summary;
        var style = baseDoc.Style;
        var vertical = baseDoc.Vertical;
        var characters = baseDoc.Characters;
        var items = new List<MossLayoutItem>(baseDoc.Items);

        var docChanges = new List<string>();
        var itemChanges = new List<LayoutItemChange>();

        // 1. Canvas
        if (ops.Canvas != null)
        {
            if (ops.Canvas.Width <= 0 || ops.Canvas.Height <= 0)
                throw new InvalidOperationException(
                    $"canvas 宽高必须大于 0，收到 {ops.Canvas.Width}x{ops.Canvas.Height}");
            if (ops.Canvas.Width != width || ops.Canvas.Height != height)
                docChanges.Add($"canvas: {width}x{height} -> {ops.Canvas.Width}x{ops.Canvas.Height}");
            width = ops.Canvas.Width;
            height = ops.Canvas.Height;
        }

        // 2. Summary / Style / Vertical / Characters
        if (ops.Summary != null)
        {
            var nextSummary = summary with
            {
                Caption = ops.Summary.Caption ?? summary.Caption,
                Meta = ops.Summary.Meta ?? summary.Meta,
                Canvas = ops.Summary.Canvas != null
                    ? (string.IsNullOrWhiteSpace(ops.Summary.Canvas) ? null : ops.Summary.Canvas.Trim())
                    : summary.Canvas,
                Palette = ops.Summary.Palette ?? summary.Palette,
            };
            summary = nextSummary;
            docChanges.Add("summary");
        }

        if (ops.Style != null)
        {
            var nextStyle = string.IsNullOrWhiteSpace(ops.Style) ? null : ops.Style.Trim();
            if (!string.Equals(style, nextStyle, StringComparison.Ordinal))
                docChanges.Add($"style: {style ?? "(none)"} -> {nextStyle ?? "(none)"}");
            style = nextStyle;
        }

        if (ops.Vertical.HasValue)
        {
            if (vertical != ops.Vertical.Value)
                docChanges.Add($"vertical: {FormatBool(vertical)} -> {FormatBool(ops.Vertical.Value)}");
            vertical = ops.Vertical.Value;
        }

        if (ops.Characters != null)
        {
            characters = ops.Characters.Count == 0 ? null : ops.Characters.ToArray();
            docChanges.Add($"characters({ops.Characters.Count})");
        }

        // 3. Remove
        if (ops.Remove is { Count: > 0 })
        {
            foreach (var rawId in ops.Remove)
            {
                var id = rawId?.Trim() ?? "";
                var idx = FindIndexById(items, id);
                if (idx < 0)
                    throw new InvalidOperationException(
                        $"remove 指定的元素不存在: '{rawId}'（{ExistingIdsHint(items)}）");
                var removed = items[idx];
                items.RemoveAt(idx);
                itemChanges.Add(new LayoutItemChange(removed.Id, "removed", removed.Rect, null));
            }
        }

        // 4. Add
        if (ops.Add is { Count: > 0 })
        {
            var usedIds = new HashSet<string>(items.Select(i => i.Id), StringComparer.Ordinal);
            // 先占位本次 Add 中显式声明的 id，并立即判重
            for (var i = 0; i < ops.Add.Count; i++)
            {
                var adding = ops.Add[i]
                    ?? throw new InvalidOperationException($"add[{i}] 不能为 null");
                if (string.IsNullOrWhiteSpace(adding.Id)) continue;
                var explicitId = adding.Id.Trim();
                if (!usedIds.Add(explicitId))
                    throw new InvalidOperationException(
                        $"add[{i}] 的 id '{explicitId}' 已存在或重复");
            }

            var nextSeq = 1;
            for (var i = 0; i < ops.Add.Count; i++)
            {
                var adding = ops.Add[i]!;
                var id = string.IsNullOrWhiteSpace(adding.Id)
                    ? NextAutoId(usedIds, ref nextSeq)
                    : adding.Id.Trim();
                var added = adding with { Id = id };
                items.Add(added);
                itemChanges.Add(new LayoutItemChange(id, "added", null, added.Rect));
            }
        }

        // 5. Update
        if (ops.Update is { Count: > 0 })
        {
            foreach (var upd in ops.Update)
            {
                if (upd == null)
                    throw new InvalidOperationException("update 项不能为 null");
                var id = upd.Id?.Trim() ?? "";
                var idx = FindIndexById(items, id);
                if (idx < 0)
                    throw new InvalidOperationException(
                        $"update 指定的元素不存在: '{upd.Id}'（{ExistingIdsHint(items)}）");

                var prev = items[idx];
                var next = prev with
                {
                    Label = upd.Label != null ? upd.Label.Trim() : prev.Label,
                    Caption = upd.Caption ?? prev.Caption,
                    Rect = upd.Rect ?? prev.Rect,
                    Text = upd.Text ?? prev.Text,
                    Tags = upd.Tags != null ? (upd.Tags.Count == 0 ? null : upd.Tags.ToArray()) : prev.Tags,
                    Palette = upd.Palette != null ? (upd.Palette.Count == 0 ? null : upd.Palette.ToArray()) : prev.Palette,
                    Note = MergeOptionalString(prev.Note, upd.Note),
                    Size = upd.Size ?? prev.Size,
                    Font = MergeOptionalString(prev.Font, upd.Font),
                    Role = MergeOptionalString(prev.Role, upd.Role),
                    Shape = MergeOptionalString(prev.Shape, upd.Shape),
                    Frame = MergeOptionalString(prev.Frame, upd.Frame),
                    Camera = MergeOptionalString(prev.Camera, upd.Camera),
                    Bubble = MergeOptionalString(prev.Bubble, upd.Bubble),
                    Character = MergeOptionalString(prev.Character, upd.Character),
                    CharacterTag = MergeOptionalString(prev.CharacterTag, upd.CharacterTag),
                };
                items[idx] = next;
                itemChanges.Add(new LayoutItemChange(next.Id, "updated", prev.Rect, next.Rect));
            }
        }

        // 6. Move（顺序执行，支持后一项相对前一项的新位置定位）
        if (ops.Move is { Count: > 0 })
        {
            foreach (var mv in ops.Move)
            {
                if (mv == null)
                    throw new InvalidOperationException("move 项不能为 null");
                if (mv.Transform == null)
                    throw new InvalidOperationException($"move（id='{mv.Id}'）缺少 transform");
                var id = mv.Id?.Trim() ?? "";
                var idx = FindIndexById(items, id);
                if (idx < 0)
                    throw new InvalidOperationException(
                        $"move 指定的元素不存在: '{mv.Id}'（{ExistingIdsHint(items)}）");

                var prev = items[idx];
                LayoutRect? relativeRect = null;
                if (!string.IsNullOrWhiteSpace(mv.Transform.RelativeTo))
                {
                    var relId = mv.Transform.RelativeTo.Trim();
                    if (string.Equals(relId, prev.Id, StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            $"move（id='{prev.Id}'）不能以自身作为 relativeTo 参考元素");
                    var relIdx = FindIndexById(items, relId);
                    if (relIdx < 0)
                        throw new InvalidOperationException(
                            $"move（id='{prev.Id}'）的 relativeTo 指向不存在的元素: '{relId}'（{ExistingIdsHint(items)}）");
                    relativeRect = items[relIdx].Rect;
                }

                var afterRect = BoxTransformOps.Apply(prev.Rect, mv.Transform, width, height, relativeRect);
                items[idx] = prev with { Rect = afterRect };
                itemChanges.Add(new LayoutItemChange(
                    prev.Id,
                    "moved",
                    prev.Rect,
                    afterRect,
                    $"({prev.Rect.X},{prev.Rect.Y},{prev.Rect.W}x{prev.Rect.H}) -> ({afterRect.X},{afterRect.Y},{afterRect.W}x{afterRect.H})"));
            }
        }

        // 7. Reorder（必须是当前全部元素 id 的严格排列）
        if (ops.Reorder is { Count: > 0 })
        {
            var byId = items.ToDictionary(it => it.Id, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var reordered = new List<MossLayoutItem>(items.Count);
            foreach (var rawId in ops.Reorder)
            {
                var id = rawId?.Trim() ?? "";
                if (!byId.TryGetValue(id, out var found))
                    throw new InvalidOperationException(
                        $"reorder 包含不存在的 id: '{rawId}'（{ExistingIdsHint(items)}）");
                if (!seen.Add(id))
                    throw new InvalidOperationException($"reorder 包含重复的 id: '{id}'");
                reordered.Add(found);
            }

            if (seen.Count != items.Count)
            {
                var missing = items.Where(it => !seen.Contains(it.Id)).Select(it => it.Id);
                throw new InvalidOperationException(
                    $"reorder 必须列出全部元素 id，缺少：{string.Join("、", missing)}");
            }

            items = reordered;
            docChanges.Add($"reorder({string.Join(",", items.Select(it => it.Id))})");
        }

        var nextDoc = NormalizeAndValidate(new MossLayoutDoc(
            width, height, summary, items, style, vertical, characters));

        var summaryParts = new List<string>();
        if (docChanges.Count > 0)
            summaryParts.AddRange(docChanges);
        foreach (var c in itemChanges)
        {
            summaryParts.Add(c.Detail != null ? $"{c.Action} {c.Id}: {c.Detail}" : $"{c.Action} {c.Id}");
        }

        var summaryText = summaryParts.Count == 0
            ? $"无变更（画布 {nextDoc.Width}x{nextDoc.Height}，{nextDoc.Items.Count} 个元素）"
            : $"画布 {beforeW}x{beforeH}->{nextDoc.Width}x{nextDoc.Height}，元素 {beforeCount}->{nextDoc.Items.Count}；{string.Join("；", summaryParts)}";

        return new LayoutPatchResult(
            nextDoc,
            beforeW,
            beforeH,
            nextDoc.Width,
            nextDoc.Height,
            beforeCount,
            nextDoc.Items.Count,
            itemChanges,
            docChanges,
            summaryText);
    }

    static string NextAutoId(HashSet<string> usedIds, ref int nextSeq)
    {
        while (true)
        {
            var candidate = $"m{nextSeq:D2}";
            nextSeq++;
            if (usedIds.Add(candidate))
                return candidate;
        }
    }

    static int FindIndexById(List<MossLayoutItem> items, string id)
    {
        for (var i = 0; i < items.Count; i++)
            if (string.Equals(items[i].Id, id, StringComparison.Ordinal))
                return i;
        return -1;
    }

    static string ExistingIdsHint(IReadOnlyList<MossLayoutItem> items) =>
        items.Count == 0
            ? "当前版面没有元素"
            : "现有 id：" + string.Join("、", items.Select(i => i.Id));

    static string? MergeOptionalString(string? current, string? patch) =>
        patch == null ? current : (string.IsNullOrWhiteSpace(patch) ? null : patch);

    static string FormatBool(bool? value) =>
        value.HasValue ? (value.Value ? "true" : "false") : "default";

    static bool TryExactInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<int>(out value)) return true;
        if (v.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue)
        {
            value = (int)l;
            return true;
        }
        if (v.TryGetValue<double>(out var d)
            && double.IsFinite(d)
            && Math.Abs(d - Math.Round(d)) <= double.Epsilon
            && d >= int.MinValue && d <= int.MaxValue)
        {
            value = (int)Math.Round(d);
            return true;
        }
        return false;
    }

    static string Shape(JsonNode? n)
    {
        if (n == null) return "缺失/null";
        var raw = n.ToJsonString();
        return " " + (raw.Length <= 80 ? raw : raw[..80] + "…");
    }
}
