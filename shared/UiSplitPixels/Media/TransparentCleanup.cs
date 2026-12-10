using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace SpritePipeline.Core.Media;

/// <summary>一次清理的统计。BodyFound=false 表示整张图没有实心主体，去雾只做了 alpha≤2 清零。</summary>
public sealed record CleanupStats(int HazeClearedPx, int FringeRepairedPx, bool BodyFound);

/// <summary>
/// 编码图清理结果。Changed=false 时 Bytes/Ext 即调用方原样传入的字节与扩展名（不重编码）；
/// Stats 为 null 表示根本没进入像素处理（无法解码、不透明图等）。
/// </summary>
public sealed record CleanupResult(byte[] Bytes, string Ext, bool Changed, CleanupStats? Stats);

/// <summary>
/// 带 alpha 的图像产物落盘前的统一清理（生成 / 抠图 / 拆层共用）两道：
/// 1. 不可见区域清理（去雾）：抠图模型常在整张背景留 alpha 1~4 的雾，以及与主体断开的淡斑点，清掉；
/// 2. 描边修复（去白边）：半透明边缘像素残留白底颜色，重着色为物体自身的边缘色，只改 RGB，永不改 alpha。
/// 口径分别取自 clean_haze.py（去雾）与 edge-clean.mjs（去白边），这里是 C# 版本。
/// 核心算法只用 SkiaSharp 做编解码，零引擎依赖。
/// </summary>
public static class TransparentCleanup
{
    // ───── 去雾常量 ─────

    /// <summary>alpha ≤ 此值的像素一律清零（肉眼不可见的雾）。</summary>
    const byte ZeroAtOrBelow = 2;
    /// <summary>连通域标记只统计 alpha 大于此值的像素（4 邻域）。</summary>
    const byte ConnectAbove = 4;
    /// <summary>含有 alpha 大于此值像素的连通块才算“实心主体”。</summary>
    const byte SolidAbove = 128;
    /// <summary>主体外允许保留的半透明像素距离（Manhattan 距离，4 邻域 BFS），超出的清零。</summary>
    const int NearRadius = 3;

    // ───── 描边修复常量 ─────

    /// <summary>alpha ≤ 此值视为透明区（背景），距离场从这里起算。</summary>
    const byte TransparentAtOrBelow = 16;
    /// <summary>邻居 alpha 大于此值才算“可见颜色”（参与阻挡判断与锚色取样）。</summary>
    const byte VisibleAbove = 16;
    /// <summary>发白：三通道最小值 ≥ 此值。</summary>
    const byte WhiteMin = 40;
    /// <summary>发白：最大-最小通道 ≤ 此值（近似无彩色，浅金/奶油色不算白）。</summary>
    const int SatMax = 20;
    /// <summary>只处理 0 &lt; alpha ≤ 此值的半透明像素；实心像素（252~255）永不改色。</summary>
    const byte MaxAlpha = 251;
    /// <summary>检查带宽度：距透明区 ≤ 此值的像素才可能被染。</summary>
    const int FringeWidth = 2;
    /// <summary>每层染色强度，下标 = 离透明区距离（0、1、2）。1 = 全改为锚色，0.5 = 锚色与原色各半。</summary>
    static readonly double[] FringeWeights = { 1.0, 1.0, 0.5 };
    /// <summary>取锚色时的最大 Chebyshev 环半径。</summary>
    const int AnchorRadius = 4;
    /// <summary>距离场里“很远”的占位值。</summary>
    const byte FarDistance = byte.MaxValue;

    /// <summary>
    /// 在原地清理直通（非预乘）RGBA：先去雾，再修描边。长度必须为 width*height*4。
    /// </summary>
    public static CleanupStats Apply(byte[] rgba, int width, int height)
    {
        CheckSize(rgba, width, height);
        var haze = ClearHaze(rgba, width, height, out var bodyFound);
        var fringe = RepairFringe(rgba, width, height);
        return new CleanupStats(haze, fringe, bodyFound);
    }

    /// <summary>
    /// 去不可见区域（原地）。返回 alpha 由 &gt;0 变为 0 的像素数。
    /// 规则：alpha ≤ 2 清零；alpha &gt;4 的像素按 4 邻域连通成块，含实心像素（alpha &gt;128）的块为主体；
    /// 主体外保留 Manhattan 距离 ≤ 3 的半透明像素，其余清零。整张图没有主体时只做 alpha ≤ 2 清零（不判断、不误杀）。
    /// 所有 alpha 清零的像素 RGB 同时置 0。
    /// </summary>
    public static int ClearHaze(byte[] rgba, int width, int height, out bool bodyFound)
    {
        CheckSize(rgba, width, height);
        var n = width * height;
        var alpha = new byte[n];
        for (var i = 0; i < n; i++) alpha[i] = rgba[i * 4 + 3];

        // 第 1 步：alpha ≤ 2 清零。
        var cleared = 0;
        for (var i = 0; i < n; i++)
        {
            if (alpha[i] != 0 && alpha[i] <= ZeroAtOrBelow)
            {
                alpha[i] = 0;
                cleared++;
            }
        }

        // 第 2 步：4 邻域连通标记（alpha > 4），迭代栈实现，不递归（图像可达 4096²）。
        // label[i] = 连通块编号（0 = 不在任何块内）；solidOfLabel[编号] = 该块是否含实心像素。
        var label = new int[n];
        var solidOfLabel = new List<bool> { false };
        var stack = new Stack<int>();
        Span<int> nb = stackalloc int[4];
        for (var start = 0; start < n; start++)
        {
            if (label[start] != 0 || alpha[start] <= ConnectAbove) continue;
            var id = solidOfLabel.Count;
            var solid = false;
            solidOfLabel.Add(false);
            label[start] = id;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var idx = stack.Pop();
                if (alpha[idx] > SolidAbove) solid = true;
                var m = Neighbors4(idx, width, height, nb);
                for (var k = 0; k < m; k++)
                {
                    var j = nb[k];
                    if (label[j] == 0 && alpha[j] > ConnectAbove)
                    {
                        label[j] = id;
                        stack.Push(j);
                    }
                }
            }
            solidOfLabel[id] = solid;
        }

        bodyFound = false;
        for (var id = 1; id < solidOfLabel.Count; id++)
        {
            if (solidOfLabel[id])
            {
                bodyFound = true;
                break;
            }
        }

        // 第 3~4 步（仅当存在主体）：主体 = 实心块的并集；主体外保留 Manhattan 距离 ≤ 3 的像素，其余清零。
        // 没有主体时无从判断什么是雾（可能只是一张柔光/阴影图层），整张不动，只保留第 1 步的结果。
        if (bodyFound)
        {
            var dist = new byte[n];
            Array.Fill(dist, FarDistance);
            var queue = new Queue<int>();
            for (var i = 0; i < n; i++)
            {
                if (label[i] != 0 && solidOfLabel[label[i]])
                {
                    dist[i] = 0;
                    queue.Enqueue(i);
                }
            }
            while (queue.Count > 0)
            {
                var idx = queue.Dequeue();
                var d = dist[idx];
                if (d >= NearRadius) continue;
                var m = Neighbors4(idx, width, height, nb);
                for (var k = 0; k < m; k++)
                {
                    var j = nb[k];
                    if (dist[j] == FarDistance)
                    {
                        dist[j] = (byte)(d + 1);
                        queue.Enqueue(j);
                    }
                }
            }

            // 第 5~6 步：不在 near（距主体 > 3）的非零 alpha 清零。body 自身 dist=0 必保留。
            for (var i = 0; i < n; i++)
            {
                if (alpha[i] != 0 && dist[i] > NearRadius)
                {
                    alpha[i] = 0;
                    cleared++;
                }
            }
        }

        // 第 7 步：alpha 为 0 的像素 RGB 置 0；写回 alpha。
        for (var i = 0; i < n; i++)
        {
            var o = i * 4;
            rgba[o + 3] = alpha[i];
            if (alpha[i] == 0)
            {
                rgba[o] = 0;
                rgba[o + 1] = 0;
                rgba[o + 2] = 0;
            }
        }
        return cleared;
    }

    /// <summary>
    /// 修描边（原地，只改 RGB）。返回被重着色的像素数。
    /// 距透明区 ≤2 层、发白（近似无彩色的亮色）的半透明像素，按 alpha 从小到大（外层先定）重着色为
    /// 其外侧一圈之内的物体边缘色（锚色）。外侧还有未染的可见颜色（勾线等）的像素不染。
    /// </summary>
    public static int RepairFringe(byte[] rgba, int width, int height)
    {
        CheckSize(rgba, width, height);
        var n = width * height;
        var alpha = new byte[n];
        for (var i = 0; i < n; i++) alpha[i] = rgba[i * 4 + 3];
        // 快照：所有读取都来自原始颜色，写入只落在 rgba，保证先染的像素不会污染后面的锚色。
        var src = (byte[])rgba.Clone();

        // 距离场：8 邻域 BFS，离透明区（alpha ≤ 16）的步数，只算到 FringeWidth，其余 Far。
        var dist = new byte[n];
        Array.Fill(dist, FarDistance);
        var frontier = new List<int>();
        for (var i = 0; i < n; i++)
        {
            if (alpha[i] <= TransparentAtOrBelow)
            {
                dist[i] = 0;
                frontier.Add(i);
            }
        }
        for (var d = 1; d <= FringeWidth; d++)
        {
            var next = new List<int>();
            foreach (var i in frontier)
            {
                var x = i % width;
                var y = i / width;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        var xx = x + dx;
                        var yy = y + dy;
                        if (xx < 0 || yy < 0 || xx >= width || yy >= height) continue;
                        var j = yy * width + xx;
                        if (dist[j] == FarDistance)
                        {
                            dist[j] = (byte)d;
                            next.Add(j);
                        }
                    }
                }
            }
            frontier = next;
        }

        // 候选 = 检查带内、半透明、发白的像素。
        var isCand = new bool[n];
        var cand = new List<int>();
        for (var i = 0; i < n; i++)
        {
            if (dist[i] <= FringeWidth && alpha[i] > 0 && IsWhite(src, i, alpha[i]))
            {
                isCand[i] = true;
                cand.Add(i);
            }
        }
        // 按 alpha 升序（外层先定），同 alpha 按像素下标升序，保证结果确定。
        cand.Sort((p, q) => alpha[p] != alpha[q] ? alpha[p].CompareTo(alpha[q]) : p.CompareTo(q));

        var dyed = new bool[n];
        var repaired = 0;
        foreach (var p in cand)
        {
            var a = alpha[p];
            var x = p % width;
            var y = p / width;

            // 阻挡：外侧（8 邻域内 alpha 比它低）有一个可见、且未被染的像素 → 它外面还有颜色，不是紧贴背景的白边。
            var blocked = false;
            for (var dy = -1; dy <= 1 && !blocked; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var xx = x + dx;
                    var yy = y + dy;
                    if (xx < 0 || yy < 0 || xx >= width || yy >= height) continue;
                    var j = yy * width + xx;
                    var aj = alpha[j];
                    if (aj < a && aj > VisibleAbove && !dyed[j])
                    {
                        blocked = true;
                        break;
                    }
                }
            }
            if (blocked) continue;

            if (!TryAnchor(src, alpha, isCand, width, height, p, out var anchor)) continue;

            var wt = FringeWeights[dist[p]];
            if (wt <= 0) continue;
            var o = p * 4;
            rgba[o] = Blend(src[o], anchor.R, wt);
            rgba[o + 1] = Blend(src[o + 1], anchor.G, wt);
            rgba[o + 2] = Blend(src[o + 2], anchor.B, wt);
            dyed[p] = true;
            repaired++;
        }

        // 不变量校验：alpha 不许变；检查带之外、全透明、实心像素的颜色不许变。违反即内部错误，不静默放行。
        for (var i = 0; i < n; i++)
        {
            var o = i * 4;
            if (rgba[o + 3] != alpha[i])
                throw new InvalidOperationException($"内部错误：描边修复改动了 alpha（像素 {i}）");
            var colorChanged = rgba[o] != src[o] || rgba[o + 1] != src[o + 1] || rgba[o + 2] != src[o + 2];
            if (!colorChanged) continue;
            if (dist[i] > FringeWidth)
                throw new InvalidOperationException($"内部错误：检查带之外的像素被改色（像素 {i}）");
            if (alpha[i] == 0 || alpha[i] > MaxAlpha)
                throw new InvalidOperationException($"内部错误：{(alpha[i] == 0 ? "全透明" : "实心")}像素被改色（像素 {i}）");
        }
        return repaired;
    }

    /// <summary>
    /// 编码图（png/webp/jpg…）进出。解码为直通 RGBA（不可用预乘，否则低 alpha 像素的 RGB 会被毁）；
    /// 无 alpha 图、无法解码、两道都没改动时原样返回；有改动则重编码为 PNG（Ext="png"）。
    /// 清理过程中的异常不吞，直接抛给调用方（任务失败并带原因）。
    /// </summary>
    public static CleanupResult ProcessEncoded(byte[] bytes, string ext)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var stream = new SKMemoryStream(bytes);
        using var codec = SKCodec.Create(stream);
        if (codec == null) return Unchanged(bytes, ext, null);
        if (codec.Info.AlphaType == SKAlphaType.Opaque) return Unchanged(bytes, ext, null);

        var width = codec.Info.Width;
        var height = codec.Info.Height;
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = SKBitmap.Decode(codec, info);
        if (bitmap == null) return Unchanged(bytes, ext, null);

        var rgba = ReadPixels(bitmap);
        var stats = Apply(rgba, width, height);
        if (stats.HazeClearedPx == 0 && stats.FringeRepairedPx == 0)
            return Unchanged(bytes, ext, stats);
        return new CleanupResult(EncodePng(rgba, width, height), "png", true, stats);
    }

    // ───── 内部工具 ─────

    static CleanupResult Unchanged(byte[] bytes, string ext, CleanupStats? stats) => new(bytes, ext, false, stats);

    static void CheckSize(byte[] rgba, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), $"尺寸非法：{width}×{height}");
        if ((long)width * height * 4 != rgba.Length)
            throw new ArgumentException($"RGBA 长度 {rgba.Length} 与 {width}×{height} 不符", nameof(rgba));
    }

    /// <summary>4 邻域（上下左右）下标，写入 buf，返回个数。</summary>
    static int Neighbors4(int idx, int width, int height, Span<int> buf)
    {
        var x = idx % width;
        var y = idx / width;
        var c = 0;
        if (x > 0) buf[c++] = idx - 1;
        if (x < width - 1) buf[c++] = idx + 1;
        if (y > 0) buf[c++] = idx - width;
        if (y < height - 1) buf[c++] = idx + width;
        return c;
    }

    /// <summary>发白：0 &lt; alpha ≤ 251，三通道最小值 ≥ 40，最大-最小 ≤ 20。</summary>
    static bool IsWhite(byte[] px, int i, byte a)
    {
        if (a == 0 || a > MaxAlpha) return false;
        var o = i * 4;
        var r = px[o];
        var g = px[o + 1];
        var b = px[o + 2];
        var min = Math.Min(r, Math.Min(g, b));
        var max = Math.Max(r, Math.Max(g, b));
        return min >= WhiteMin && max - min <= SatMax;
    }

    /// <summary>
    /// 取锚色：从 p 向外按 Chebyshev 环 r=1..AnchorRadius 扫描，取第一个含有效像素的环，
    /// 用 alpha 加权平均 RGB。有效 = alpha ≥ p 的 alpha、alpha &gt; 16、且不是候选（发白半透明）像素。
    /// </summary>
    static bool TryAnchor(byte[] src, byte[] alpha, bool[] isCand, int width, int height, int p,
        out (double R, double G, double B) anchor)
    {
        var a = alpha[p];
        var x = p % width;
        var y = p / width;
        for (var ring = 1; ring <= AnchorRadius; ring++)
        {
            double sr = 0, sg = 0, sb = 0, sw = 0;
            for (var dy = -ring; dy <= ring; dy++)
            {
                for (var dx = -ring; dx <= ring; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != ring) continue;
                    var xx = x + dx;
                    var yy = y + dy;
                    if (xx < 0 || yy < 0 || xx >= width || yy >= height) continue;
                    var k = yy * width + xx;
                    var ak = alpha[k];
                    if (ak < a || ak <= VisibleAbove || isCand[k]) continue;
                    var wk = (double)ak;
                    sr += src[k * 4] * wk;
                    sg += src[k * 4 + 1] * wk;
                    sb += src[k * 4 + 2] * wk;
                    sw += wk;
                }
            }
            if (sw > 0)
            {
                anchor = (sr / sw, sg / sw, sb / sw);
                return true;
            }
        }
        anchor = default;
        return false;
    }

    /// <summary>orig×(1-wt) + anchor×wt，四舍五入到 0~255。</summary>
    static byte Blend(byte orig, double anchor, double wt)
    {
        var v = orig * (1 - wt) + anchor * wt;
        return (byte)Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), 0, 255);
    }

    /// <summary>把解码出的直通 RGBA 按行拷出（忽略位图行补齐）。</summary>
    static byte[] ReadPixels(SKBitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var rgba = new byte[width * height * 4];
        var basePtr = bitmap.GetPixels();
        var rowBytes = bitmap.RowBytes;
        var rowLen = width * 4;
        for (var y = 0; y < height; y++)
            Marshal.Copy(IntPtr.Add(basePtr, y * rowBytes), rgba, y * rowLen, rowLen);
        return rgba;
    }

    /// <summary>直通 RGBA → PNG（保留 RGB 与 alpha，不预乘）。</summary>
    static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var basePtr = bitmap.GetPixels();
        var rowBytes = bitmap.RowBytes;
        var rowLen = width * 4;
        for (var y = 0; y < height; y++)
            Marshal.Copy(rgba, y * rowLen, IntPtr.Add(basePtr, y * rowBytes), rowLen);
        using var image = SKImage.FromBitmap(bitmap) ?? throw new InvalidOperationException("PNG 编码失败（构造图像）");
        using var data = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidOperationException("PNG 编码失败");
        return data.ToArray();
    }
}
