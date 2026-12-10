using System;
using System.Collections.Generic;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 图片尺寸统一基建:显式 W/H 或 档位+比例 → 基准宽高 → 倍数对齐 → 面积钳(保比例) → 边长钳(保比例)。
/// 各 provider 只负责选 Policy + 输出格式,不再各自实现换算。
/// </summary>
internal static class ImageSizeMapper
{
    /// <summary>
    /// 换算策略。
    /// Multiple:对齐倍数(8/16)。
    /// TierAreas:总像素档("1K"→1024² …);TierLongEdges:长边档("1k"→1024 …)——二选一。
    /// 档位表查找区分大小写(大小写归一由调用方负责);空/未命中 → 默认档("2K"/"2k")。
    /// MinArea/MaxArea:总像素钳(可空=不钳,等比保比例);MinEdge/MaxEdge:边长钳(可空=不钳,保比例)。
    /// Fallback:算不出合法宽高(w/h≤0)时的兜底。
    /// </summary>
    internal sealed record Policy(
        int Multiple,
        IReadOnlyDictionary<string, double>? TierAreas,
        IReadOnlyDictionary<string, int>? TierLongEdges,
        long? MinArea, long? MaxArea,
        int? MinEdge, int? MaxEdge,
        (int W, int H) Fallback);

    internal static (int W, int H) Map(int? width, int? height, string? aspect, string? sizeTier, Policy policy)
    {
        var mult = policy.Multiple;
        var ratio = ParseAspect(aspect) ?? 1.0;   // 非法/空比例按方图算;基准也算不出才走 Fallback

        int w, h;
        if (width is > 0 && height is > 0)
        {
            // 显式 W/H 优先:直接采用,只对齐倍数(下限一个倍数,防止对齐到 0)。
            w = SnapDown(width.Value, mult);
            h = SnapDown(height.Value, mult);
        }
        else if (policy.TierAreas is { } areas)
        {
            // 总像素档:按比例的平方根拆宽高,floor 后对齐。
            if (!TryGetTier(areas, sizeTier, out var total)) return policy.Fallback;
            w = AlignDown((int)Math.Sqrt(total * ratio), mult);
            h = AlignDown((int)Math.Sqrt(total / ratio), mult);
        }
        else if (policy.TierLongEdges is { } longEdges)
        {
            // 长边档:长边取档位值,短边按比例 Round,再对齐。
            if (!TryGetTier(longEdges, sizeTier, out var longEdge)) return policy.Fallback;
            if (ratio >= 1) { w = longEdge; h = AlignDown((int)Math.Round(longEdge / ratio), mult); }
            else { h = longEdge; w = AlignDown((int)Math.Round(longEdge * ratio), mult); }
        }
        else return policy.Fallback;

        (w, h) = ClampArea(w, h, policy);
        (w, h) = ClampEdges(w, h, policy);
        return w <= 0 || h <= 0 ? policy.Fallback : (w, h);
    }

    /// <summary>解析 "16:9" 形比例;空/非法 → null(调用方按 1.0 算)。</summary>
    static double? ParseAspect(string? aspect)
    {
        if (string.IsNullOrWhiteSpace(aspect)) return null;
        var parts = aspect.Split(':');
        if (parts.Length != 2
            || !double.TryParse(parts[0], out var aw) || !double.TryParse(parts[1], out var ah)
            || aw <= 0 || ah <= 0)
            return null;
        return aw / ah;
    }

    /// <summary>档位查找:空/未命中回退默认档("2K" 或 "2k")。</summary>
    static bool TryGetTier<T>(IReadOnlyDictionary<string, T> tiers, string? tier, out T value)
    {
        if (!string.IsNullOrEmpty(tier) && tiers.TryGetValue(tier, out value!)) return true;
        if (tiers.TryGetValue("2K", out value!)) return true;
        if (tiers.TryGetValue("2k", out value!)) return true;
        value = default!;
        return false;
    }

    /// <summary>总像素钳进 [MinArea, MaxArea]:等比缩/抬,对齐 Multiple,保比例。边下限取 MinEdge(无边长钳策略时一个对齐倍数)。</summary>
    static (int W, int H) ClampArea(int w, int h, Policy p)
    {
        var area = (long)w * h;
        var floor = p.MinEdge ?? p.Multiple;
        if (p.MaxArea is { } maxArea && area > maxArea)
        {
            // 超上限:等比缩小,floor 对齐;仍超界则长边逐步收。
            var k = Math.Sqrt((double)maxArea / area);
            w = Math.Max(floor, AlignDown((int)(w * k), p.Multiple));
            h = Math.Max(floor, AlignDown((int)(h * k), p.Multiple));
            while ((long)w * h > maxArea)
            {
                if (w >= h) w = Math.Max(floor, w - p.Multiple);
                else h = Math.Max(floor, h - p.Multiple);
            }
        }
        else if (p.MinArea is { } minArea && area > 0 && area < minArea)
        {
            // 低于下限:等比抬升,ceil 对齐;仍不足则长边逐步抬。
            var k = Math.Sqrt((double)minArea / area);
            w = Math.Max(floor, AlignUp((int)Math.Ceiling(w * k), p.Multiple));
            h = Math.Max(floor, AlignUp((int)Math.Ceiling(h * k), p.Multiple));
            while ((long)w * h < minArea)
            {
                if (w >= h) w += p.Multiple;
                else h += p.Multiple;
            }
        }
        return (w, h);
    }

    /// <summary>边长钳:长边超 MaxEdge 等比收,短边不足 MinEdge 等比抬(抬完再收一次上限),保比例。</summary>
    static (int W, int H) ClampEdges(int w, int h, Policy p)
    {
        if (p.MaxEdge is { } maxEdge) (w, h) = ScaleToMaxEdge(w, h, maxEdge, p.Multiple);
        if (p.MinEdge is { } minEdge)
        {
            var min = Math.Min(w, h);
            if (min > 0 && min < minEdge)
            {
                var k = (double)minEdge / min;
                w = AlignUp((int)Math.Round(w * k), p.Multiple);
                h = AlignUp((int)Math.Round(h * k), p.Multiple);
                if (p.MaxEdge is { } maxEdge2) (w, h) = ScaleToMaxEdge(w, h, maxEdge2, p.Multiple);
            }
        }
        return (w, h);
    }

    static (int W, int H) ScaleToMaxEdge(int w, int h, int maxEdge, int mult)
    {
        var max = Math.Max(w, h);
        if (max <= maxEdge) return (w, h);
        var k = (double)maxEdge / max;
        return (Math.Max(mult, AlignDown((int)Math.Round(w * k), mult)),
                Math.Max(mult, AlignDown((int)Math.Round(h * k), mult)));
    }

    static int AlignDown(int v, int m) => v / m * m;
    static int AlignUp(int v, int m) => (v + m - 1) / m * m;
    static int SnapDown(int v, int m) => Math.Max(m, AlignDown(v, m));
}
