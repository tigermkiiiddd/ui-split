using System;
using System.Collections.Generic;
using System.Globalization;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 语义化几何变换操作参数（§18 单一实现：MOSS 版面 Patch、拆 UI 规划与 MoveBox 共用）。
/// 执行顺序固定：① Align（相对参考元素或画布 + margin）→ ② 尺寸（W/H/Dw/Dh + 9 方位 Anchor，默认 top-left）→ ③ 平移（dx/dy/方向偏移）→ ④ 画布边界校验/钳制。
/// </summary>
public sealed record BoxTransform(
    int? Up = null,
    int? Down = null,
    int? Left = null,
    int? Right = null,
    int? Dx = null,
    int? Dy = null,
    int? W = null,
    int? H = null,
    int? Dw = null,
    int? Dh = null,
    string? Anchor = null,
    string? Align = null,
    string? RelativeTo = null,
    int? Margin = null,
    bool Clamp = false);

/// <summary>
/// 矩形语义化几何变换纯函数引擎（无副作用、零引擎依赖）。
/// </summary>
public static class BoxTransformOps
{
    public const string DefaultAnchor = "top-left";

    static readonly string ValidAlignList =
        "left | right | top | bottom | center-x | center-y | center | above | below | left-of | right-of";

    static readonly string ValidAnchorList =
        "top-left（缺省）| top | top-right | left | center | right | bottom-left | bottom | bottom-right";

    /// <summary>
    /// 对矩形执行语义化变换。
    /// 顺序固定：① Align → ② 尺寸（W/H/Dw/Dh + 9 方位 Anchor，缺省 top-left）→ ③ 平移 → ④ 画布越界校验或钳制（仅当 canvasW &gt; 0 &amp;&amp; canvasH &gt; 0）。
    /// </summary>
    public static LayoutRect Apply(
        LayoutRect current,
        BoxTransform op,
        int canvasW,
        int canvasH,
        LayoutRect? relativeRect = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(op);

        var x = current.X;
        var y = current.Y;
        var w = current.W;
        var h = current.H;

        // 提前校验 anchor（即使尺寸没变也立即捕获拼写错误）
        var (anchorFx, anchorFy) = ParseAnchor(op.Anchor);

        // ① Align（相对 relativeRect 或画布 + margin）
        if (!string.IsNullOrWhiteSpace(op.Align))
        {
            var align = op.Align.Trim().ToLowerInvariant();
            var margin = op.Margin ?? 0;

            var requiresRelative = align is "above" or "below" or "left-of" or "right-of";
            if (requiresRelative && relativeRect == null)
                throw new InvalidOperationException(
                    $"align=\"{align}\" 需要参考元素（必须提供 relativeTo / relativeRect）");

            if (!string.IsNullOrWhiteSpace(op.RelativeTo) && relativeRect == null)
                throw new InvalidOperationException(
                    $"已指定 relativeTo=\"{op.RelativeTo}\"，但未传入参考矩形 relativeRect");

            LayoutRect refRect;
            if (relativeRect != null)
            {
                refRect = relativeRect;
            }
            else
            {
                if (canvasW <= 0 || canvasH <= 0)
                    throw new InvalidOperationException(
                        $"align=\"{align}\" 对齐画布需要有效的画布尺寸（当前 {canvasW}x{canvasH}）");
                refRect = new LayoutRect(0, 0, canvasW, canvasH);
            }

            switch (align)
            {
                case "left":
                    x = refRect.X + margin;
                    break;
                case "right":
                    x = refRect.X + refRect.W - w - margin;
                    break;
                case "top":
                    y = refRect.Y + margin;
                    break;
                case "bottom":
                    y = refRect.Y + refRect.H - h - margin;
                    break;
                case "center-x":
                    x = refRect.X + CenterOffset(refRect.W, w);
                    break;
                case "center-y":
                    y = refRect.Y + CenterOffset(refRect.H, h);
                    break;
                case "center":
                    x = refRect.X + CenterOffset(refRect.W, w);
                    y = refRect.Y + CenterOffset(refRect.H, h);
                    break;
                case "above":
                    y = refRect.Y - h - margin;
                    break;
                case "below":
                    y = refRect.Y + refRect.H + margin;
                    break;
                case "left-of":
                    x = refRect.X - w - margin;
                    break;
                case "right-of":
                    x = refRect.X + refRect.W + margin;
                    break;
                default:
                    throw new InvalidOperationException(
                        $"未知 align: '{op.Align}'（只支持 {ValidAlignList}）");
            }
        }
        else if (!string.IsNullOrWhiteSpace(op.RelativeTo) && relativeRect == null)
        {
            throw new InvalidOperationException(
                $"已指定 relativeTo=\"{op.RelativeTo}\"，但未提供 align 或参考矩形 relativeRect");
        }

        // ② 尺寸（W/H/Dw/Dh 结合 9 方位 Anchor，默认 top-left）
        var newW = (op.W ?? w) + (op.Dw ?? 0);
        var newH = (op.H ?? h) + (op.Dh ?? 0);
        if (newW <= 0 || newH <= 0)
        {
            throw new InvalidOperationException(
                $"变换后的宽高必须大于 0：原尺寸 {w}x{h}，结果 {newW}x{newH}（w={FormatOpt(op.W)}, h={FormatOpt(op.H)}, dw={FormatOpt(op.Dw)}, dh={FormatOpt(op.Dh)}）");
        }

        if (newW != w)
            x += (int)Math.Floor((w - newW) * anchorFx);
        if (newH != h)
            y += (int)Math.Floor((h - newH) * anchorFy);
        w = newW;
        h = newH;

        // ③ 平移（dx = (Dx ?? 0) + (Right ?? 0) - (Left ?? 0)，dy = (Dy ?? 0) + (Down ?? 0) - (Up ?? 0)）
        var dx = (op.Dx ?? 0) + (op.Right ?? 0) - (op.Left ?? 0);
        var dy = (op.Dy ?? 0) + (op.Down ?? 0) - (op.Up ?? 0);
        x += dx;
        y += dy;

        // ④ 边界处理（仅当画布尺寸有效时检查）
        if (canvasW > 0 && canvasH > 0)
        {
            if (op.Clamp)
            {
                if (w > canvasW)
                {
                    w = canvasW;
                    x = 0;
                }
                else
                {
                    if (x < 0) x = 0;
                    if (x + w > canvasW) x = canvasW - w;
                }

                if (h > canvasH)
                {
                    h = canvasH;
                    y = 0;
                }
                else
                {
                    if (y < 0) y = 0;
                    if (y + h > canvasH) y = canvasH - h;
                }
            }
            else
            {
                var violations = new List<string>(4);
                if (x < 0) violations.Add($"左越界 {-x}px");
                if (y < 0) violations.Add($"上越界 {-y}px");
                if (x + w > canvasW) violations.Add($"右越界 {x + w - canvasW}px");
                if (y + h > canvasH) violations.Add($"下越界 {y + h - canvasH}px");

                if (violations.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"变换后的框 ({x},{y}) {w}x{h} 超出画布 {canvasW}x{canvasH}：{string.Join("、", violations)}。" +
                        "请调整参数或设 clamp=true 贴边钳制进画布");
                }
            }
        }

        return new LayoutRect(x, y, w, h);
    }

    /// <summary>重载适配 <see cref="UiSplitBbox"/>，供 ui_split_plan 与 MoveBox 复用（§18 单一实现）。</summary>
    public static UiSplitBbox Apply(
        UiSplitBbox current,
        BoxTransform op,
        int canvasW,
        int canvasH,
        UiSplitBbox? relativeRect = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        var cur = new LayoutRect(current.X, current.Y, current.W, current.H);
        var rel = relativeRect == null
            ? null
            : new LayoutRect(relativeRect.X, relativeRect.Y, relativeRect.W, relativeRect.H);
        var res = Apply(cur, op, canvasW, canvasH, rel);
        return UiSplitBbox.From(res.X, res.Y, res.W, res.H);
    }

    /// <summary>重载适配 <see cref="BboxMask.Box"/>，供蒙版与几何工具复用（§18 单一实现）。</summary>
    public static BboxMask.Box Apply(
        BboxMask.Box current,
        BoxTransform op,
        int canvasW,
        int canvasH,
        BboxMask.Box? relativeRect = null)
    {
        var cur = new LayoutRect(current.X, current.Y, current.W, current.H);
        var rel = relativeRect is { } r
            ? new LayoutRect(r.X, r.Y, r.W, r.H)
            : null;
        var res = Apply(cur, op, canvasW, canvasH, rel);
        return new BboxMask.Box(res.X, res.Y, res.W, res.H);
    }

    static int CenterOffset(int containerSize, int itemSize) =>
        (int)Math.Floor((containerSize - itemSize) * 0.5);

    static (double Fx, double Fy) ParseAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor))
            return (0.0, 0.0); // 默认 top-left

        return anchor.Trim().ToLowerInvariant() switch
        {
            "top-left" or "topleft" => (0.0, 0.0),
            "top" => (0.5, 0.0),
            "top-right" or "topright" => (1.0, 0.0),
            "left" => (0.0, 0.5),
            "center" => (0.5, 0.5),
            "right" => (1.0, 0.5),
            "bottom-left" or "bottomleft" => (0.0, 1.0),
            "bottom" => (0.5, 1.0),
            "bottom-right" or "bottomright" => (1.0, 1.0),
            _ => throw new InvalidOperationException(
                $"未知 anchor: '{anchor}'（只支持 {ValidAnchorList}）"),
        };
    }

    static string FormatOpt(int? v) =>
        v.HasValue ? v.Value.ToString(CultureInfo.InvariantCulture) : "null";
}
