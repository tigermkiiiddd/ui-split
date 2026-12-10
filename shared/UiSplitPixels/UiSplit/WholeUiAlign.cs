using System;
using System.Collections.Generic;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 整图提取结果的**逐件局部对齐**。
///
/// ## 为什么需要它
///
/// 整图送模型（<see cref="UiSplitService.WholeExtract"/>）一次调用就能把背景/角色移除、UI 全保留，
/// 但模型重画时会有位置漂移：实测 1936×1088 被输出成 2048×1153，叠回原图整体下移 12px；
/// 把输入先缩成模型输出尺寸并显式要求同尺寸后，全图最佳偏移降到 3px，**但局部仍有差异**
/// （全图单一平移解释不了 27.0 的残差）。
///
/// 而整图结果最终要**拆成智能图层**——每件本来就要切一次。所以对齐不该追求「把整张图挪正」，
/// 而应**逐件算出它自己的偏移，用它来切这一件**：切得准，图层落回原 bbox 就准。
/// 对齐与拆层是同一件事。
///
/// ## 算法（每件独立，全整数）
///
/// 1. 源图上取该件 bbox 那块作模板（灰度）；
/// 2. 在返回图上以 bbox 为中心、外扩 <c>search</c> 像素滑动；
/// 3. **只在返回图 alpha 不透明的像素上算误差**——模型没画的地方本来就透明，
///    算进去会把「空白」当成「对不上」；
/// 4. 取误差最小处为该件的偏移；
/// 5. 覆盖率过低（这件没画）或最优点不优于零偏移（内容对不上）→ 判未对齐，不出素材，不猜。
/// </summary>
public static class WholeUiAlign
{
    /// <summary>一件的对齐结果。</summary>
    public sealed record AlignedCell(
        string ElementId,
        string Name,
        BboxMask.Box Frame,      // 原图 bbox（= 落层位置）
        int Dx,
        int Dy,
        double Error,            // 最佳位置的灰度平均误差（0 = 完全一致）
        double ZeroError,        // 零偏移时的误差（最优点不优于它 = 没对上）
        double Coverage,         // 区域内返回图不透明像素占比（模型画了多少）
        byte[]? Png)             // 按 bbox+offset 切出的素材；未对齐 / 没画 = null
    {
        /// <summary>
        /// **误差上限**：灰度平均差超过它就说明内容对不上，不是「对齐稍微偏了点」。
        ///
        /// 实测锚点（2026-11-26，两批真实整图结果）：
        /// - micu 正确抠出 UI：误差 10~34（绝大多数 15~25）
        /// - qwen-edit 输出一张**纯白图**：误差 152~194
        /// 所以 60 是明确的分界——小于它是「同一件东西、位置微调」，大于它是「根本不是那件东西」。
        ///
        /// **不能只用「比零偏移好一点」判定**：纯白图那次，error 194.03 vs zeroError 194.35，
        /// 只差 0.3 也满足 `err <= zero`，于是 59 件全被判「通过」——假阳性。
        /// </summary>
        public const double MaxError = 60;

        /// <summary>能不能拿去落层：切出了素材、偏移优于零偏移、且**误差本身够小**。</summary>
        public bool Usable => Png != null && Error <= ZeroError + 1e-9 && Error <= MaxError;
    }

    public sealed record Result(
        IReadOnlyList<AlignedCell> Cells,
        int SourceW, int SourceH,
        int ReturnedW, int ReturnedH);

    /// <summary>
    /// 逐件对齐并切出。返回每件自己的偏移、误差、覆盖率与素材。
    /// </summary>
    /// <param name="sourcePng">源图（尺寸与返回图不同时自动缩到返回图尺寸再比）。</param>
    /// <param name="returnedPng">模型返回图（带 alpha：UI 不透明、被移除处透明）。</param>
    /// <param name="items">已知 bbox 的元素（通常是 job 的元素清单，坐标是**原图**坐标）。</param>
    /// <param name="search">搜索半径（像素）。默认 12，覆盖实测漂移量。</param>
    /// <param name="alphaThreshold">alpha 大于它才算「模型画了」。</param>
    /// <param name="minCoverage">区域内不透明像素低于这个比例 → 判「这件没画」。</param>
    public static Result Align(
        byte[] sourcePng, byte[] returnedPng,
        IReadOnlyList<(string Id, string Name, BboxMask.Box Box)> items,
        int search = 12, int alphaThreshold = 8, double minCoverage = 0.15)
    {
        if (items == null || items.Count == 0)
            throw new InvalidOperationException("逐件对齐至少要一件元素");

        using var srcBmp = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidOperationException("源图无法解码");
        using var retBmp = SKBitmap.Decode(returnedPng)
            ?? throw new InvalidOperationException("返回图无法解码");

        var W = retBmp.Width;
        var H = retBmp.Height;
        var srcW = srcBmp.Width;
        var srcH = srcBmp.Height;

        // 源图不是返回图尺寸 → 先缩到同尺寸，否则所有偏移都混着缩放误差
        using var srcFit = srcW == W && srcH == H ? null : Resize(srcBmp, W, H);
        var src = srcFit ?? srcBmp;

        var graySrc = ToGray(src);
        var grayRet = ToGray(retBmp);
        var alpha = AlphaOf(retBmp);

        var cells = new List<AlignedCell>(items.Count);
        foreach (var (id, name, box) in items)
        {
            // bbox 是原图坐标 → 换算到返回图坐标系（整数等比）
            var frameInRet = ScaleBox(box, srcW, srcH, W, H);
            var f = frameInRet.ClampTo(W, H);
            if (f is not { } fr)
            {
                cells.Add(new AlignedCell(id, name, box, 0, 0,
                    double.NaN, double.NaN, 0, null));
                continue;
            }

            var (dx, dy, err, zeroErr) = Search(graySrc, grayRet, alpha, W, H, fr,
                search, alphaThreshold);
            var cover = Coverage(alpha, W, H, fr, alphaThreshold);

            byte[]? png = null;
            // 三个条件缺一不可：
            // ① 有可比的误差（不是 NaN = 这块真画了东西）
            // ② 误差够小（内容确实是这件，不是"随便找了个最像的位置"）
            // ③ 偏移优于零偏移（对齐真的起作用了）
            var aligns = !double.IsNaN(err)
                         && err <= AlignedCell.MaxError
                         && err <= zeroErr + 1e-9
                         && cover >= minCoverage;
            if (aligns)
            {
                var cut = new BboxMask.Box(fr.X + dx, fr.Y + dy, fr.W, fr.H).ClampTo(W, H);
                if (cut is { } c)
                {
                    using var piece = CropWithAlpha(retBmp, c);
                    png = Encode(piece);
                }
            }

            cells.Add(new AlignedCell(id, name, box, dx, dy, err, zeroErr, cover, png));
        }

        return new Result(cells, srcW, srcH, W, H);
    }

    /// <summary>在搜索窗口内找误差最小的偏移（只统计返回图不透明像素）。</summary>
    static (int Dx, int Dy, double Error, double ZeroError) Search(
        byte[] graySrc, byte[] grayRet, byte[] alpha, int W, int H,
        BboxMask.Box f, int search, int alphaThreshold)
    {
        var bestErr = double.MaxValue;
        var bestDx = 0;
        var bestDy = 0;
        var zeroErr = double.NaN;

        for (var dy = -search; dy <= search; dy++)
        {
            for (var dx = -search; dx <= search; dx++)
            {
                var err = MeanError(graySrc, grayRet, alpha, W, H, f, dx, dy,
                    alphaThreshold, out var counted);
                if (counted == 0) continue;            // 这块一个不透明像素都没有
                if (dx == 0 && dy == 0) zeroErr = err;
                if (err < bestErr) { bestErr = err; bestDx = dx; bestDy = dy; }
            }
        }
        return bestErr == double.MaxValue
            ? (0, 0, double.NaN, double.NaN)   // 整块没有不透明像素：没画，不是「偏移 0」
            : (bestDx, bestDy, bestErr, zeroErr);
    }

    /// <summary>某偏移下，模板区域内的平均灰度差（只计返回图 alpha 不透明处）。</summary>
    static double MeanError(byte[] graySrc, byte[] grayRet, byte[] alpha, int W, int H,
        BboxMask.Box f, int dx, int dy, int alphaThreshold, out int counted)
    {
        counted = 0;
        long sum = 0;
        for (var y = f.Y; y < f.Bottom; y++)
        {
            var ry = y + dy;
            if (ry < 0 || ry >= H) continue;
            for (var x = f.X; x < f.Right; x++)
            {
                var rx = x + dx;
                if (rx < 0 || rx >= W) continue;
                var ri = ry * W + rx;
                if (alpha[ri] <= alphaThreshold) continue;   // 模型没画这里，不算误差
                var si = y * W + x;                          // 缩放后同尺寸，下标一一对应
                sum += Math.Abs(graySrc[si] - grayRet[ri]);
                counted++;
            }
        }
        return counted == 0 ? double.NaN : sum / (double)counted;
    }

    /// <summary>区域内返回图不透明像素的占比。</summary>
    static double Coverage(byte[] alpha, int W, int H, BboxMask.Box f, int alphaThreshold)
    {
        var total = 0;
        var solid = 0;
        for (var y = Math.Max(0, f.Y); y < Math.Min(H, f.Bottom); y++)
            for (var x = Math.Max(0, f.X); x < Math.Min(W, f.Right); x++)
            {
                total++;
                if (alpha[y * W + x] > alphaThreshold) solid++;
            }
        return total == 0 ? 0 : solid / (double)total;
    }

    // ─────────────────────────── 位图工具 ───────────────────────────

    static byte[] ToGray(SKBitmap bmp)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var g = new byte[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var c = bmp.GetPixel(x, y);
                g[y * w + x] = (byte)((c.Red * 299 + c.Green * 587 + c.Blue * 114) / 1000);
            }
        return g;
    }

    static byte[] AlphaOf(SKBitmap bmp)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var a = new byte[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                a[y * w + x] = bmp.GetPixel(x, y).Alpha;
        return a;
    }

    static SKBitmap Resize(SKBitmap src, int w, int h)
    {
        var dst = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(src, new SKRect(0, 0, src.Width, src.Height), new SKRect(0, 0, w, h),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return dst;
    }

    static SKBitmap CropWithAlpha(SKBitmap src, BboxMask.Box box)
    {
        var dst = new SKBitmap(new SKImageInfo(box.W, box.H, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(src,
            new SKRect(box.X, box.Y, box.Right, box.Bottom),
            new SKRect(0, 0, box.W, box.H),
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.Nearest));
        return dst;
    }

    static byte[] Encode(SKBitmap bmp)
    {
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("裁片编码失败");
        return data.ToArray();
    }

    /// <summary>bbox 从「原图坐标系」换算到目标尺寸坐标系（整数等比）。</summary>
    static BboxMask.Box ScaleBox(BboxMask.Box box, int fromW, int fromH, int toW, int toH)
    {
        var x = (int)((long)box.X * toW / Math.Max(1, fromW));
        var y = (int)((long)box.Y * toH / Math.Max(1, fromH));
        var w = Math.Max(1, (int)((long)box.W * toW / Math.Max(1, fromW)));
        var h = Math.Max(1, (int)((long)box.H * toH / Math.Max(1, fromH)));
        return new BboxMask.Box(x, y, w, h);
    }
}
