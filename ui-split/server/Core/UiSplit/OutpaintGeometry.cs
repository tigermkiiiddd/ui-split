using System;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 扩图几何（原 ComfyUI 扩图 Provider 的纯几何段，本地图工作流裁撤后由编辑器扩图路由继续使用）：
/// 扩图量不是用户填的，是量出来的——图自身四周有多少透明像素，就往外扩多少。
/// 用户把画布往外拉大之后，多出来的透明区就是他要补的范围。所以唯一几何输入是
/// 「图 + 已知的透明边距」，不需要像素输入框，也不会出现「填的数与画布不符」这种错位。
/// </summary>
public static class OutpaintGeometry
{
    /// <summary>扩充像素的取整栅格（生成侧 latent 对齐格）。</summary>
    internal const int PadMultiple = 16;

    /// <summary>判定像素「不透明」的 alpha 下限（与抠图/拆 UI 同一口径，只滤解码噪声）。</summary>
    internal const int AlphaThreshold = 8;

    /// <summary>
    /// 扩图的唯一几何入口：量透明边距 → 把「原图+四边」的总尺寸对齐到 16 的倍数。
    /// 两步在这里收口，调用方只拿到最终 pads，不自己再算一遍（避免两处取整口径漂移）。
    /// 全透明图 / 完全没有外扩边距 = 显式报错（不静默出一张没变化的图）。
    /// </summary>
    public static OutpaintPlan MeasureOutpaintPads(byte[] sourcePng, string modelId)
    {
        var wanted = MeasurePads(sourcePng)
            ?? throw new InvalidOperationException(
                $"源图（{modelId}）没有任何不透明像素（全透明），无法量出扩图范围——请先给图放上内容");
        if (wanted.IsEmpty)
            throw new InvalidOperationException(
                "源图四周没有透明边距（内容已铺满画布），没有可扩的区域——请先把画布往外拉大再扩图");
        using var bmp = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidOperationException("扩图源图无法解码（仅支持有效的 PNG/JPEG/WebP）");
        var generated = SnapOutpaintCanvas(bmp.Width, bmp.Height, wanted);
        var trim = OutpaintTrimRect(bmp.Width, bmp.Height, wanted, generated);
        return new OutpaintPlan(wanted, generated, trim);
    }

    /// <summary>
    /// 量出一张图四周的透明边距（像素），即「真正有内容的外接框」到画布四边的距离。
    /// 全透明图返回 null（没有任何内容作锚点，扩图无意义）。
    /// 四条边各自量——用户可能只往右边拉宽，左边就是 0。
    ///
    /// **不在这里取整**：16 对齐约束的是**输出整图的宽高**，不是扩出来的那一截。
    /// 边距是几何事实（图上有多少透明像素就补多少），由 <see cref="SnapOutpaintCanvas"/> 在
    /// 「原图 + 四边」合成总尺寸后统一对齐。
    /// </summary>
    internal static OutpaintPads? MeasurePads(byte[] png)
    {
        var box = BboxMask.AlphaBounds(png, AlphaThreshold);
        if (box is not { } b) return null;
        using var bmp = SKBitmap.Decode(png);
        if (bmp == null) return null;
        return new OutpaintPads(
            Math.Max(0, b.X),
            Math.Max(0, bmp.Width - (b.X + b.W)),
            Math.Max(0, b.Y),
            Math.Max(0, bmp.Height - (b.Y + b.H)));
    }

    /// <summary>
    /// 生成尺寸向上取整到 16 的倍数：缺的那几像素补到**外扩侧**，绝不落到原图上
    /// （补到原图侧会把原图裁掉或加黑边）。只有一侧有外扩就补那一侧；两侧都有就补右侧/下侧。
    ///
    /// 为什么对齐总尺寸而不是对齐扩出量：生成侧的 latent 按整图宽高除以 16 分格，
    /// 只对齐扩出量、总尺寸还是会落成非 16 倍数（原图宽高本就随意），照样被模型静默改尺寸。
    ///
    /// **多补的这部分不算用户的画布**：出图后由 <see cref="OutpaintTrimRect"/> 裁掉，
    /// 用户拿到的永远是他拉出来的那个精确尺寸。取整只为喂给模型，不该改变成品。
    /// </summary>
    internal static OutpaintPads SnapOutpaintCanvas(int srcW, int srcH, OutpaintPads pads)
    {
        var totalW = srcW + pads.Left + pads.Right;
        var totalH = srcH + pads.Top + pads.Bottom;
        var addW = (PadMultiple - totalW % PadMultiple) % PadMultiple;
        var addH = (PadMultiple - totalH % PadMultiple) % PadMultiple;

        var left = pads.Left;
        var right = pads.Right;
        var top = pads.Top;
        var bottom = pads.Bottom;

        if (addW > 0)
        {
            // 优先补有外扩的一侧；两侧都没扩（用户没拉宽）就补右侧——那是新增的透明带，不伤原图。
            if (right > 0 || left == 0) right += addW;
            else left += addW;
        }
        if (addH > 0)
        {
            if (bottom > 0 || top == 0) bottom += addH;
            else top += addH;
        }
        return new OutpaintPads(left, right, top, bottom);
    }

    /// <summary>
    /// 出图后要保留的矩形 = 生成画布裁掉「为了让总尺寸对齐 16 而多补的那几像素」。
    /// 多补的零头恒在右侧/下侧（<see cref="SnapOutpaintCanvas"/> 的补法），所以裁剪矩形
    /// 从 (0,0) 起、宽高 = 原图 + 用户真正要的四边。
    /// <para>裁剪量恒为 <c>generated - wanted</c>，两者都是我们的值，不依赖图里内容——</para>
    /// 所以这里用「生成 pads − 用户 pads」直接算，不需要再解码出图量尺寸。
    /// </summary>
    internal static (int X, int Y, int W, int H)? OutpaintTrimRect(
        int srcW, int srcH, OutpaintPads wanted, OutpaintPads generated)
    {
        var cutW = generated.Left + generated.Right - (wanted.Left + wanted.Right);
        var cutH = generated.Top + generated.Bottom - (wanted.Top + wanted.Bottom);
        if (cutW <= 0 && cutH <= 0) return null; // 本来就对齐，不用裁

        var keepW = srcW + wanted.Left + wanted.Right;
        var keepH = srcH + wanted.Top + wanted.Bottom;
        // 保留区在原图坐标系里的起点：生成时若把零头补在了左/上，起点要相应右/下移。
        var keepX = generated.Left - wanted.Left;
        var keepY = generated.Top - wanted.Top;
        return (keepX, keepY, keepW, keepH);
    }
}

/// <summary>四边外扩像素（左/右/上/下）。</summary>
public readonly record struct OutpaintPads(int Left, int Right, int Top, int Bottom)
{
    public bool IsEmpty => Left == 0 && Right == 0 && Top == 0 && Bottom == 0;

    public override string ToString() => $"左{Left} 右{Right} 上{Top} 下{Bottom}";
}

/// <summary>
/// 一次扩图的几何计划：
/// <para><paramref name="Wanted" /> = 用户画布真实要的四边（图里量出来多少就是多少，成品按它算）。</para>
/// <para><paramref name="Generated" /> = 喂给模型的四边（向上取整到 16 的倍数，只为满足 latent 分格）。</para>
/// <para><paramref name="Trim" /> = 出图后要裁掉的矩形（把取整多补的那几像素切掉），null=本来就对齐。</para>
/// </summary>
public sealed record OutpaintPlan(OutpaintPads Wanted, OutpaintPads Generated, (int X, int Y, int W, int H)? Trim);
