using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 改画布尺寸的后端唯一实现（PS「图像 &gt; 画布大小」口径，与前端 <c>web/src/image/canvasSize.ts</c> 同规则：
/// 那份是编辑器里的镜像，规则以这里为准）。
///
/// 口径：
/// - **不重采样**：图层像素与宽高都不变，只按锚点整体平移（平移量 = 边长差 × 锚点系数，整数、向负取整）。
/// - 扩大 = 新增透明区；缩小 = 超出部分落在画布外，图层仍在文档里（导出时裁），不做钳制。
/// - 曲线层没有像素、作用范围恒为整幅画布：直接重置为新画布整幅，不参与平移。
/// - 只动 <c>canvas.w/h</c> 与每个图层的 <c>x/y</c>；其余字段原样保留。
/// </summary>
public static class CanvasResize
{
    /// <summary>画布单边上限（与前端 MAX_CANVAS_SIDE 同值：8192）。</summary>
    public const int MaxCanvasSide = 8192;

    /// <summary>MOSS / Qwen-Image 的画布对齐倍数（宽高必须是它的整数倍）。</summary>
    public const int Multiple = 16;

    /// <summary>锚点：横纵两轴各取一个位置（-1=起点 / 0=居中 / 1=终点）。缺省 = 居中（PS 同款）。</summary>
    public readonly record struct Anchor(int X, int Y)
    {
        static double Factor(int pos) => pos switch { -1 => 0.0, 1 => 1.0, _ => 0.5 };

        public double FactorX => Factor(X);
        public double FactorY => Factor(Y);

        public static Anchor Center => new(0, 0);

        /// <summary>锚点名 → 锚点；不认识返回 null（调用方如实报错，不猜）。</summary>
        public static Anchor? Parse(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return Center;
            return name.Trim().ToLowerInvariant() switch
            {
                "center" => Center,
                "top-left" or "topleft" => new Anchor(-1, -1),
                "top" => new Anchor(0, -1),
                "top-right" or "topright" => new Anchor(1, -1),
                "left" => new Anchor(-1, 0),
                "right" => new Anchor(1, 0),
                "bottom-left" or "bottomleft" => new Anchor(-1, 1),
                "bottom" => new Anchor(0, 1),
                "bottom-right" or "bottomright" => new Anchor(1, 1),
                _ => null,
            };
        }
    }

    /// <summary>单轴平移量（整数像素）。居中时奇数差取 floor（向负方向取整，结果确定）。</summary>
    public static int Offset(int oldSide, int newSide, double factor)
        => (int)Math.Floor((newSide - oldSide) * factor);

    /// <summary>把图层文档改成新画布尺寸（不重采样、按锚点平移）。返回新文档 JSON 与平移量。</summary>
    public static (string DocJson, int Dx, int Dy) Resize(string docJson, int width, int height, Anchor anchor)
    {
        if (JsonNode.Parse(docJson) is not JsonObject doc)
            throw new InvalidOperationException("图层文档不是 JSON 对象");
        if (doc["canvas"] is not JsonObject canvas)
            throw new InvalidOperationException("图层文档缺少 canvas（画布尺寸的承载）");

        var oldW = ReadInt(canvas["w"]) ?? 0;
        var oldH = ReadInt(canvas["h"]) ?? 0;
        var dx = Offset(oldW, width, anchor.FactorX);
        var dy = Offset(oldH, height, anchor.FactorY);

        if (doc["layers"] is JsonArray layers)
        {
            foreach (var node in layers)
            {
                if (node is not JsonObject layer) continue;
                var kind = layer["kind"] is JsonValue kv && kv.TryGetValue<string>(out var k) ? k : "pixel";
                if (kind == "curve")
                {
                    // 曲线层没有像素，作用范围恒为整幅画布：重置为新画布整幅。
                    layer["x"] = 0;
                    layer["y"] = 0;
                    layer["w"] = width;
                    layer["h"] = height;
                    continue;
                }
                layer["x"] = (ReadInt(layer["x"]) ?? 0) + dx;
                layer["y"] = (ReadInt(layer["y"]) ?? 0) + dy;
            }
        }

        canvas["w"] = width;
        canvas["h"] = height;
        return (doc.ToJsonString(), dx, dy);
    }

    static int? ReadInt(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        return null;
    }

    /// <summary>16 的倍数校验的两个候选（向下 / 向上）。已整除时两值相同。</summary>
    public static (int Floor, int Ceil) NearestMultiples(int value)
    {
        var floor = value / Multiple * Multiple;
        var ceil = floor == value ? value : floor + Multiple;
        return (floor, ceil);
    }

    /// <summary>
    /// 画布宽高的硬校验：必须是 16 的正整数倍（MOSS / Qwen-Image 的画布约束）。
    /// **不自动取整**（§20 禁止兜底补丁）：非法值直接拒绝，并把上下两个最近合法值告诉调用方。
    /// </summary>
    /// <summary>
    /// 宽高一起校验（16 的正整数倍）：**两边的问题一次报全**，不让调用方改完宽再撞高、白跑一轮。
    /// 不自动取整，每个不合规的边给出向下/向上最近合法值。
    /// </summary>
    public static void RequireMultiple16(string widthField, int width, string heightField, int height)
    {
        var problems = new List<string>();
        foreach (var (field, value) in new[] { (widthField, width), (heightField, height) })
        {
            if (value <= 0) { problems.Add($"{field} 必须是正整数，收到 {value}"); continue; }
            if (value % Multiple == 0) continue;
            var (floor, ceil) = NearestMultiples(value);
            problems.Add($"{field}={value} 不是 {Multiple} 的倍数（最近合法值：向下 {floor.ToString(CultureInfo.InvariantCulture)}、向上 {ceil.ToString(CultureInfo.InvariantCulture)}）");
        }
        if (problems.Count == 0) return;
        throw new InvalidOperationException(
            string.Join("；", problems) +
            $"。生图的硬约束：画布宽高都必须是 {Multiple} 的倍数，不自动取整，按上面的值选好宽高一次重调。");
    }
}
