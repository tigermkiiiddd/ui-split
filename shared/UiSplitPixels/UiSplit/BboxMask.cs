using System;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// bbox → 蒙版图（拆 UI 流水线的确定性工具，不另起 mask 通道）。
///
/// **极性口径（单一出处，2026-11-11 核对后的结论）**：
/// 生产链上真正的口径是「**透明 = 要编辑的区域**」——编辑器的新建蒙版是全白 alpha 255，
/// 黑笔涂抹是把 alpha 削到 0（`destination-out`），Goohai loader 再取 `mask = 1 - alpha/255`。
/// `ImageTaskRequest.Mask` 的注释写的是「涂过 = 不透明 = 编辑区」，与这条实际链路相反；
/// 那份注释描述的是它的消费者（OpenAI 系用 `InpaintMaskConverter.ToTransparentEditsPng` 做 255-a 反转）
/// 之前的一层语义，而 Goohai 不走那个转换器。
///
/// 所以这里产出的蒙版与**编辑器保存的蒙版同形**：要拆的元素 bbox **内部透明（alpha=0）**、
/// 其余不透明（alpha=255），全图同尺寸、RGB 全白。这样它和人在编辑器里涂出来的蒙版走同一条提交路径，
/// 不需要给 bbox 另写一套上传，也不需要在 provider 侧做任何极性特判。
/// </summary>
public static class BboxMask
{
    /// <summary>蒙版里的矩形（原图像素，左上原点）。</summary>
    public readonly record struct Box(int X, int Y, int W, int H)
    {
        public int Right => X + W;
        public int Bottom => Y + H;

        public bool Intersects(Box o)
            => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;

        /// <summary>四边各向外扩 n 像素（矩形四边各扩；椭圆的外接框各扩 = 长短半轴各加 n）。n=0 原样返回。</summary>
        public Box Inflate(int n) => n == 0 ? this : new Box(X - n, Y - n, W + 2 * n, H + 2 * n);

        /// <summary>裁到 [0,width)×[0,height) 内；完全在图外返回 null。</summary>
        public Box? ClampTo(int width, int height)
        {
            var x0 = Math.Max(0, X);
            var y0 = Math.Max(0, Y);
            var x1 = Math.Min(width, Right);
            var y1 = Math.Min(height, Bottom);
            return x1 > x0 && y1 > y0 ? new Box(x0, y0, x1 - x0, y1 - y0) : null;
        }
    }

    /// <summary>
    /// 按 imgW×imgH 生成蒙版 PNG：boxes 覆盖处透明（编辑区），其余不透明白。
    /// 空 boxes = 全不透明（等于「哪里都不改」）。越界的 box 会被裁进图内；完全在图外则忽略
    /// ——调用方要拒绝的话自己先校验（这里不做静默兜底之外的猜测）。
    /// </summary>
    public static byte[] Render(int imgW, int imgH, params Box[] boxes)
        => Paint(imgW, imgH, boxes, ShapeRect);

    /// <summary>
    /// 单个元素的形状蒙版（极性同 Render：形状内透明 = 编辑区）。
    /// ellipse = bbox 内切椭圆（bbox 为正方形即正圆）；rect = 方框。
    /// </summary>
    public static byte[] RenderShaped(int imgW, int imgH, Box box, string shape)
        => Paint(imgW, imgH, new[] { box }, RequireShape(shape));

    /// <summary>
    /// 发给工作流的元素遮罩，挖掉邻居（源头挡侵染）：
    /// 1. 形状蒙版 <paramref name="shapeBox"/>（元素框外扩 maskGrowPx 之后）内透明（编辑区）；
    /// 2. 与 <paramref name="ownBox"/>（元素自身框，不外扩）**不相交**的邻居框，外扩 <paramref name="reach"/> 像素后整块涂回不透明（不改），
    ///    使工作流内部再扩张（外扩 + 羽化）也碰不到邻居；与自身框相交的嵌套元素不挖（框套内容靠移除提示词说明保留什么）；
    /// 3. 最后把自身框（按 <paramref name="shape"/>）重新涂透明：挖洞永不侵入本元素自身框。
    /// 极性同 RenderShaped：透明 = 编辑区。
    /// </summary>
    public static byte[] RenderCarved(int imgW, int imgH, Box shapeBox, string shape, Box ownBox,
        System.Collections.Generic.IReadOnlyList<Box> neighbours, int reach)
    {
        if (imgW <= 0 || imgH <= 0)
            throw new ArgumentOutOfRangeException(nameof(imgW), $"蒙版尺寸必须为正: {imgW}x{imgH}");
        if (reach < 0) throw new ArgumentOutOfRangeException(nameof(reach), $"挖邻居的范围不能为负: {reach}");
        RequireShape(shape);

        using var bmp = new SKBitmap(new SKImageInfo(imgW, imgH, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var clear = new SKPaint { BlendMode = SKBlendMode.Clear };
        using var white = new SKPaint { Color = new SKColor(255, 255, 255, 255) };
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(255, 255, 255, 255));
            DrawShape(canvas, shapeBox.ClampTo(imgW, imgH), shape, clear);
            foreach (var n in neighbours)
            {
                if (n.Intersects(ownBox)) continue; // 嵌套元素不挖
                if (n.Inflate(reach).ClampTo(imgW, imgH) is not { } nb) continue;
                canvas.DrawRect(new SKRect(nb.X, nb.Y, nb.Right, nb.Bottom), white);
            }
            DrawShape(canvas, ownBox.ClampTo(imgW, imgH), shape, clear);
        }
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("蒙版编码失败");
        return data.ToArray();
    }

    static void DrawShape(SKCanvas canvas, Box? box, string shape, SKPaint paint)
    {
        if (box is not { } b) return;
        var r = new SKRect(b.X, b.Y, b.Right, b.Bottom);
        if (shape == ShapeEllipse) canvas.DrawOval(r, paint);
        else canvas.DrawRect(r, paint);
    }

    /// <summary>形状名：rect（方框，缺省）| ellipse（圆形：框内切椭圆）。</summary>
    public const string ShapeRect = "rect";
    public const string ShapeEllipse = "ellipse";

    public static bool IsShape(string? shape) => shape is ShapeRect or ShapeEllipse;

    static string RequireShape(string shape)
        => IsShape(shape) ? shape : throw new ArgumentException($"未知形状: '{shape}'（只认 rect | ellipse）");

    static byte[] Paint(int imgW, int imgH, Box[] boxes, string shape)
    {
        if (imgW <= 0 || imgH <= 0)
            throw new ArgumentOutOfRangeException(nameof(imgW), $"蒙版尺寸必须为正: {imgW}x{imgH}");

        using var bmp = new SKBitmap(new SKImageInfo(imgW, imgH, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(bmp))
        {
            // 底：全不透明白（不编辑）
            canvas.Clear(new SKColor(255, 255, 255, 255));
            // 洞：完全透明（编辑区）
            using var clear = new SKPaint { BlendMode = SKBlendMode.Clear };
            foreach (var box in boxes)
            {
                if (box.ClampTo(imgW, imgH) is not { } b) continue;
                var r = new SKRect(b.X, b.Y, b.Right, b.Bottom);
                if (shape == ShapeEllipse) canvas.DrawOval(r, clear);
                else canvas.DrawRect(r, clear);
            }
        }
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("蒙版编码失败");
        return data.ToArray();
    }

    /// <summary>
    /// 从抠图产物反推 bbox：抠图是带透明通道的 PNG，取非透明像素的外接框。
    /// 全透明（抠空）返回 null —— 调用方据此判断这次抠图没有产出，不拿个空框继续。
    /// </summary>
    public static Box? AlphaBounds(byte[] png, byte alphaThreshold = 8)
    {
        using var bmp = SKBitmap.Decode(png)
            ?? throw new InvalidOperationException("抠图无法解码，仅支持有效的 PNG/JPEG/WebP");
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < bmp.Height; y++)
        {
            for (var x = 0; x < bmp.Width; x++)
            {
                if (bmp.GetPixel(x, y).Alpha <= alphaThreshold) continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
        }
        return maxX < 0 ? null : new Box(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }
}
