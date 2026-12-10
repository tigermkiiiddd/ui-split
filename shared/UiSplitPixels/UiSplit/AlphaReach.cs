using System;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 采用的补图范围（权重图）。取元素抠图产物的 alpha，按抠图层落点（画布坐标裁剪框）映射回画布：
/// - alpha &gt; <see cref="BodyThreshold"/> 的像素视为「物体本身」；
/// - 距物体 growPx（配置 adoptAlphaGrowPxDefault，缺省 8）像素以内权重 1；再往外 <see cref="TransitionPx"/>（2）像素线性过渡到 0；
/// - 距离为到物体的 Chebyshev（棋盘）距离变换。
/// 理由（用户原话）：「用抠图的通道往外辐射几像素。来取移除物品图层的补图部分…他形状可控 也更干净」；
/// 「抠图的成功率比补图的高 补图的通常反会外扩很多」。定稿口径见 devlog（2026-11-12 拆 UI 采用范围）。
/// </summary>
public static class AlphaReach
{
    /// <summary>
    /// 物体本身的 alpha 阈值（0–255）：只认抠图里比较实的主体，柔光与阴影的弱 alpha 不算物体。
    /// 理由：离线对比中，阈值 8 会把抠图边缘的噪点与柔光一起当成物体，范围被撑大、拿走了邻居的像素；
    /// 16 在两个真实例上都把头像框与道具栏的主体框住，又不吃进邻居。
    /// </summary>
    public const byte BodyThreshold = 16;

    /// <summary>范围边缘的线性过渡宽度（像素）：权重 1 之外再 2px 线性降到 0。理由：让补图边界不硬切。</summary>
    public const int TransitionPx = 2;

    /// <summary>
    /// 画布坐标 → 抠图像素坐标的换算（抠图按落点框整体缩放到 crop 框里，即 cutout = crop × cutoutSize/cropSize）。
    /// 返回的是抠图像素下标（未裁进抠图尺寸；调用方自行判界）。像素中心对齐（+0.5）。
    /// </summary>
    public static (int U, int V) CutoutPixelOf(int canvasX, int canvasY, BboxMask.Box crop, int cutoutW, int cutoutH)
    {
        var u = (int)Math.Floor((canvasX + 0.5 - crop.X) * cutoutW / crop.W);
        var v = (int)Math.Floor((canvasY + 0.5 - crop.Y) * cutoutH / crop.H);
        return (u, v);
    }

    /// <summary>
    /// 构造补图权重图。window = crop 外扩 (growPx + TransitionPx) 与画布的交；window 外权重恒为 0。
    /// 权重 = clamp((growPx + TransitionPx - D) / TransitionPx, 0, 1)，D 为到物体的 Chebyshev 距离：
    /// D ≤ growPx 为 1，D = growPx+1 为 0.5，D ≥ growPx+2 为 0。
    /// </summary>
    public static Range Build(byte[] cutoutPng, BboxMask.Box crop, int canvasW, int canvasH, int growPx)
    {
        using var cutout = SKBitmap.Decode(cutoutPng) ?? throw new InvalidOperationException("抠图产物无法解码，不能取补图范围");
        if (growPx < 0) throw new ArgumentOutOfRangeException(nameof(growPx), $"补图范围外扩不能为负: {growPx}");
        if (crop.W <= 0 || crop.H <= 0) throw new InvalidOperationException($"抠图落点框为空: {crop.W}x{crop.H}");
        var reach = growPx + TransitionPx;
        var window = crop.Inflate(reach).ClampTo(canvasW, canvasH)
            ?? throw new InvalidOperationException($"抠图落点框 ({crop.X},{crop.Y},{crop.W}x{crop.H}) 完全落在画布之外");

        var dist = DistanceField(cutout, crop, window);
        var weights = new float[dist.Length];
        for (var i = 0; i < weights.Length; i++)
        {
            var d = dist[i];
            weights[i] = d < 0 ? 0f : (float)Math.Clamp((reach - d) / (double)TransitionPx, 0, 1);
        }
        return new Range(window, weights, window.W);
    }

    /// <summary>
    /// 物体标记（alpha &gt; <see cref="BodyThreshold"/> 的抠图像素映射到画布格子）后的 Chebyshev 距离场；
    /// 无物体或距离无穷远的格子为 -1。
    /// </summary>
    static int[] DistanceField(SKBitmap cutout, BboxMask.Box crop, BboxMask.Box window)
    {
        var ww = window.W;
        var wh = window.H;
        const int Inf = int.MaxValue / 4;
        var dist = new int[ww * wh];
        Array.Fill(dist, Inf);
        var anyMark = false;
        for (var v = 0; v < cutout.Height; v++)
        {
            for (var u = 0; u < cutout.Width; u++)
            {
                if (cutout.GetPixel(u, v).Alpha <= BodyThreshold) continue;
                // 抠图像素 → 画布格子（抠图比落点框密时多个抠图像素落同一格，取并集）
                var cx = crop.X + (int)Math.Floor((u + 0.5) * crop.W / cutout.Width);
                var cy = crop.Y + (int)Math.Floor((v + 0.5) * crop.H / cutout.Height);
                if (cx < window.X || cy < window.Y || cx >= window.Right || cy >= window.Bottom) continue;
                dist[(cy - window.Y) * ww + (cx - window.X)] = 0;
                anyMark = true;
            }
        }
        if (!anyMark)
        {
            Array.Fill(dist, -1);
            return dist;
        }
        ChebyshevDistance(dist, ww, wh);
        for (var i = 0; i < dist.Length; i++)
            if (dist[i] >= Inf) dist[i] = -1;
        return dist;
    }

    /// <summary>两遍扫描的 Chebyshev（棋盘）距离变换：8 邻域单位代价，对棋盘距离是精确的。</summary>
    static void ChebyshevDistance(int[] d, int w, int h)
    {
        // 前向：左、上、左上、右上
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                var m = d[i];
                if (x > 0) m = Math.Min(m, d[i - 1] + 1);
                if (y > 0)
                {
                    m = Math.Min(m, d[i - w] + 1);
                    if (x > 0) m = Math.Min(m, d[i - w - 1] + 1);
                    if (x + 1 < w) m = Math.Min(m, d[i - w + 1] + 1);
                }
                d[i] = m;
            }
        // 后向：右、下、右下、左下
        for (var y = h - 1; y >= 0; y--)
            for (var x = w - 1; x >= 0; x--)
            {
                var i = y * w + x;
                var m = d[i];
                if (x + 1 < w) m = Math.Min(m, d[i + 1] + 1);
                if (y + 1 < h)
                {
                    m = Math.Min(m, d[i + w] + 1);
                    if (x + 1 < w) m = Math.Min(m, d[i + w + 1] + 1);
                    if (x > 0) m = Math.Min(m, d[i + w - 1] + 1);
                }
                d[i] = m;
            }
    }

    /// <summary>补图权重图：窗口 + 每格权重（窗口外为 0）。</summary>
    public sealed class Range
    {
        readonly float[] _w;
        readonly int _ww;
        public BboxMask.Box Window { get; }

        internal Range(BboxMask.Box window, float[] weights, int ww)
        {
            Window = window;
            _w = weights;
            _ww = ww;
        }

        /// <summary>画布像素的权重（0..1）。</summary>
        public double Weight(int x, int y)
        {
            if (x < Window.X || y < Window.Y || x >= Window.Right || y >= Window.Bottom) return 0;
            return _w[(y - Window.Y) * _ww + (x - Window.X)];
        }
    }
}
