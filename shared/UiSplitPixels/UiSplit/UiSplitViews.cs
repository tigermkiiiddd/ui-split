using System;
using System.Collections.Generic;
using System.Linq;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 给模型看的图（`ui_split_view` 的各 mode，执行计划 §4.3）。
///
/// **图一律由后端出**：外部 agent 没有浏览器，裁片、拼图、透明通道、叠回对比都在这里做完，
/// 前端只显示后端出的结果。每张返回的图都带着「取自原图哪个矩形、缩放比例多少」，
/// 让 agent 能按原图像素坐标换算（§3.2 的 bbox 一律是原图像素）。
///
/// 透明相关的一律先画成棋盘格或灰度再送——聊天附图通道统一转 JPEG，alpha 会丢。
/// </summary>
public static class UiSplitViews
{
    /// <summary>一格的来源说明（返回给模型的文字部分用它）。</summary>
    public sealed record PanelInfo(int Index, string Label, BboxMask.Box SourceRect, double Scale);

    public sealed record ViewResult(byte[] Png, int Width, int Height, IReadOnlyList<PanelInfo> Panels)
    {
        /// <summary>若有分页，这里是「还有 N 页」的提示；0 = 一页就够。</summary>
        public int RemainingPages { get; init; }
    }

    public sealed record CropSpec(string Label, BboxMask.Box Box);

    // ─────────────────────────── 棋盘格 ───────────────────────────

    /// <summary>棋盘格底（透明区可视化的标准做法：8px 灰白格）。给 compare 的抠图格与 recompose 用。</summary>
    public static SKBitmap Checkerboard(int width, int height, int cell = 8)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "棋盘格尺寸必须为正");
        var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(bmp);
        using var light = new SKPaint { Color = new SKColor(255, 255, 255, 255) };
        using var dark = new SKPaint { Color = new SKColor(204, 204, 204, 255) };
        for (var y = 0; y * cell < height; y++)
            for (var x = 0; x * cell < width; x++)
                canvas.DrawRect(x * cell, y * cell, cell, cell, (x + y) % 2 == 0 ? light : dark);
        return bmp;
    }

    /// <summary>
    /// alpha 通道画成灰度图（不透明 = 白、透明 = 黑）——JPEG 不带 alpha，只能这样给模型看透明信息。
    /// </summary>
    public static SKBitmap AlphaAsGrayscale(SKBitmap source)
    {
        var bmp = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        for (var y = 0; y < source.Height; y++)
        {
            for (var x = 0; x < source.Width; x++)
            {
                var a = source.GetPixel(x, y).Alpha;
                bmp.SetPixel(x, y, new SKColor(a, a, a, 255));
            }
        }
        return bmp;
    }

    /// <summary>把带透明度的图画在棋盘格上（透明处不丢信息）。</summary>
    public static SKBitmap OverChecker(SKBitmap source)
    {
        var bmp = Checkerboard(source.Width, source.Height);
        using var canvas = new SKCanvas(bmp);
        canvas.DrawBitmap(source, 0, 0);
        return bmp;
    }

    // ─────────────────────────── 原图 / 区域放大 ───────────────────────────

    /// <summary>
    /// source 模式：整张原图（只缩不放），或指定区域放大（长边拉到 viewMaxEdge，倍数封顶 MaxCropZoom）。
    /// 返回的 Panels 只有一格（整图或那个区域），Scale 是它相对原图的缩放比例（放大时 >1）。
    /// </summary>
    public static ViewResult Source(byte[] sourcePng, BboxMask.Box? region, int viewMaxEdge, string subject = "原图")
    {
        using var src = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidOperationException("原图无法解码");
        var rect = region ?? new BboxMask.Box(0, 0, src.Width, src.Height);
        var clamped = rect.ClampTo(src.Width, src.Height)
            ?? throw new InvalidOperationException($"区域 ({rect.X},{rect.Y},{rect.W}x{rect.H}) 完全在原图之外");

        var (outW, outH, scale) = region == null
            ? Fit(clamped.W, clamped.H, viewMaxEdge)
            : ZoomRegion(clamped.W, clamped.H, viewMaxEdge);
        using var surface = SKSurface.Create(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建出图画布失败");
        var dst = new SKRect(0, 0, outW, outH);
        var s = new SKRect(clamped.X, clamped.Y, clamped.Right, clamped.Bottom);
        var sampling = region != null ? SamplingFor(scale)
            : scale == 1 ? SKSamplingOptions.Default
            : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        surface.Canvas.DrawBitmap(src, s, dst, sampling);

        return new ViewResult(Encode(surface), outW, outH, new[]
        {
            new PanelInfo(1, region == null ? $"{subject}整张" : $"{subject}指定区域", clamped, scale),
        });
    }

    // ─────────────────────────── bbox 框 ───────────────────────────

    /// <summary>Shape：rect 画方框，ellipse 画 bbox 内切椭圆（圆形元素，框线与遮罩形状一致）。</summary>
    public sealed record BoxSpec(string ElementId, string? Name, BboxMask.Box Box, string? State, string Shape = BboxMask.ShapeRect);

    /// <summary>
    /// boxes 模式：原图上画出所有 bbox 的框与编号（找漏掉的元素用；需求稿只否决了坐标网格，没否决画框）。
    /// 框色按状态分：灰=未做、蓝=进行中、绿=完成、红=放弃。
    /// 带 region 时只渲染该区域（同 source 的放大规则），只画与区域相交的框；被区域截断的框画截断部分。
    /// Panels 的 SourceRect 仍是原图坐标的完整 bbox，Scale 是区域的放大比例——换算：(原图坐标 - region 原点) × scale。
    /// </summary>
    public static ViewResult Boxes(byte[] sourcePng, IReadOnlyList<BoxSpec> boxes, int viewMaxEdge, BboxMask.Box? region = null)
    {
        using var src = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidOperationException("原图无法解码");
        var view = region == null
            ? new BboxMask.Box(0, 0, src.Width, src.Height)
            : region.Value.ClampTo(src.Width, src.Height)
                ?? throw new InvalidOperationException($"区域 ({region.Value.X},{region.Value.Y},{region.Value.W}x{region.Value.H}) 完全在原图之外");
        var (outW, outH, scale) = region == null
            ? Fit(src.Width, src.Height, viewMaxEdge)
            : ZoomRegion(view.W, view.H, viewMaxEdge);

        using var surface = SKSurface.Create(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建出图画布失败");
        var canvas = surface.Canvas;
        var sampling = region == null ? SKSamplingOptions.Default : SamplingFor(scale);
        canvas.DrawBitmap(src, new SKRect(view.X, view.Y, view.Right, view.Bottom), new SKRect(0, 0, outW, outH), sampling);

        using var label = new SKFont(CjkTypeface, Math.Max(10, 12 * Math.Min(2, outW / 800f)));
        using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var infos = new List<PanelInfo>();
        var stroke = Math.Max(1, (int)Math.Round(2 * Math.Max(1, scale / 2)));
        foreach (var b in boxes)
        {
            // 整图时框照原样画（越界部分也画，与旧行为一致）；区域时只取与区域相交的部分
            var drawn = region == null ? b.Box : Intersect(b.Box, view);
            if (drawn is not { } d) continue;
            var rect = new SKRect(
                (float)((d.X - view.X) * scale), (float)((d.Y - view.Y) * scale),
                (float)((d.Right - view.X) * scale), (float)((d.Bottom - view.Y) * scale));
            using var paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = stroke,
                IsAntialias = true,
                Color = StateColor(b.State),
            };
            if (b.Shape == BboxMask.ShapeEllipse)
            {
                // 圆形：整圆（不按区域截断）画成椭圆，与遮罩形状一致；区域外的部分由画布边界自然截掉。
                var full = new SKRect(
                    (float)((b.Box.X - view.X) * scale), (float)((b.Box.Y - view.Y) * scale),
                    (float)((b.Box.Right - view.X) * scale), (float)((b.Box.Bottom - view.Y) * scale));
                canvas.DrawOval(full, paint);
            }
            else
            {
                canvas.DrawRect(rect, paint);
            }

            // 编号+名称贴着框左上（越界时收到图内）
            var caption = $"{b.ElementId}{(string.IsNullOrWhiteSpace(b.Name) ? "" : " " + b.Name)}";
            var tx = Math.Max(0, rect.Left);
            var ty = Math.Max(label.Size, rect.Top - 2);
            canvas.DrawText(caption, tx, ty, label, textPaint);

            infos.Add(new PanelInfo(infos.Count + 1, caption, b.Box, scale));
        }

        return new ViewResult(Encode(surface), outW, outH, infos);
    }

    /// <summary>两矩形交集；不相交返回 null。</summary>
    static BboxMask.Box? Intersect(BboxMask.Box a, BboxMask.Box v)
    {
        var x0 = Math.Max(a.X, v.X);
        var y0 = Math.Max(a.Y, v.Y);
        var x1 = Math.Min(a.Right, v.Right);
        var y1 = Math.Min(a.Bottom, v.Bottom);
        return x1 > x0 && y1 > y0 ? new BboxMask.Box(x0, y0, x1 - x0, y1 - y0) : null;
    }

    // ─────────────────────────── 裁片拼图 ───────────────────────────

    /// <summary>每张网格图的格数上限（4×4）：格子大了，大框才放得下、看得清。</summary>
    public const int CropsPerSheet = 16;

    /// <summary>一次调用最多附几张网格图。</summary>
    public const int SheetsPerCall = 2;

    /// <summary>一次调用覆盖的元素数（= 每张格数上限 × 每次张数）；超出用 page 续取。</summary>
    public const int CropsPerCall = CropsPerSheet * SheetsPerCall;

    /// <summary>网格图长边上限：超过模型侧会再缩小，细节就丢了。</summary>
    const int SheetMaxEdge = 1536;

    /// <summary>一次调用的若干张网格图（每张都是独立的图，各自带格内来源说明）。</summary>
    public sealed record SheetBatch(IReadOnlyList<ViewResult> Sheets, int RemainingPages);

    /// <summary>
    /// crops 模式：按 bbox 逐个裁下、等比放大（上限 8 倍）拼成网格，每格上方标元素编号。
    /// 这是「预裁剪检查」的手段（用户原话：检查的最好方法就是裁剪下来单独放大）。
    /// 每张网格最多 16 格（4×4），长边不超过 SheetMaxEdge（与 viewMaxEdge 取小）；
    /// 一次调用最多 2 张（32 格），page 按这 32 格一页续取，RemainingPages 告知还剩几页。
    /// </summary>
    public static SheetBatch Crops(byte[] sourcePng, IReadOnlyList<CropSpec> crops, int viewMaxEdge, int page = 0)
    {
        if (crops.Count == 0) throw new InvalidOperationException("crops 模式至少需要一个元素");
        using var src = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidOperationException("原图无法解码");

        var totalPages = (int)Math.Ceiling(crops.Count / (double)CropsPerCall);
        if (page < 0 || page >= totalPages)
            throw new InvalidOperationException($"页码 {page} 超出范围（共 {totalPages} 页）");

        var maxEdge = Math.Min(viewMaxEdge, SheetMaxEdge);
        var pageStart = page * CropsPerCall;
        var pageItems = crops.Skip(pageStart).Take(CropsPerCall).ToList();
        var sheets = new List<ViewResult>();
        for (var s = 0; s < pageItems.Count; s += CropsPerSheet)
        {
            var slice = pageItems.Skip(s).Take(CropsPerSheet).ToList();
            sheets.Add(DrawCropSheet(src, slice, pageStart + s, maxEdge));
        }
        return new SheetBatch(sheets, Math.Max(0, totalPages - page - 1));
    }

    /// <summary>画一张网格：满 16 格用 4 列；不满则列数 ceil(sqrt(n))，不留空白行列。</summary>
    static ViewResult DrawCropSheet(SKBitmap src, IReadOnlyList<CropSpec> slice, int firstIndex, int maxEdge)
    {
        var n = slice.Count;
        var cols = n == CropsPerSheet ? 4 : (int)Math.Ceiling(Math.Sqrt(n));
        var rows = (n + cols - 1) / cols;
        const int gutter = 8;
        const int labelH = 22;
        var cellSize = CellFor(cols, rows, maxEdge, gutter, labelH);
        var width = GridWidth(cols, cellSize, gutter);
        var height = GridHeight(rows, cellSize, labelH, gutter);

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建拼图画布失败");
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(32, 32, 32, 255));

        using var font = new SKFont(CjkTypeface, 14);
        using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var infos = new List<PanelInfo>();

        for (var i = 0; i < n; i++)
        {
            var spec = slice[i];
            var clamped = spec.Box.ClampTo(src.Width, src.Height);
            var col = i % cols;
            var row = i / cols;
            var cellX = gutter + col * (cellSize + gutter);
            var cellY = gutter + row * (cellSize + labelH + gutter);
            canvas.DrawText($"{spec.Label}", cellX, cellY + 16, font, textPaint);

            if (clamped is not { } box) continue;
            var (dw, dh, scale) = FitInto(box.W, box.H, cellSize, cellSize);
            var dx = cellX + (cellSize - dw) / 2f;
            var dy = cellY + labelH + (cellSize - dh) / 2f;
            canvas.DrawBitmap(src, new SKRect(box.X, box.Y, box.Right, box.Bottom), new SKRect(dx, dy, dx + dw, dy + dh), SamplingFor(scale));
            infos.Add(new PanelInfo(firstIndex + i + 1, spec.Label, box, scale));
        }

        return new ViewResult(Encode(surface), width, height, infos);
    }

    // ─────────────────────────── 抠图前后对比 ───────────────────────────

    /// <summary>
    /// compare 模式：四格并排——输入裁片（该次尝试送进工作流的底图，调用方传入）、抠图结果（棋盘格底）、透明通道（灰度）、移除后的底图裁片。
    /// **必须含原图**（用户原话：拼图检查要包含原图）。
    /// 第四格是抠图所属那次移除尝试的移除结果；<paramref name="backgroundSource"/> 写明它来自哪次尝试（任务号），标在格上与面板说明里。
    /// </summary>
    public static ViewResult Compare(
        byte[] sourcePng, BboxMask.Box sourceRect,
        byte[] cutoutPng, byte[]? cutoutSourcePng,
        byte[] backgroundPng, BboxMask.Box backgroundRect, string backgroundSource,
        int viewMaxEdge)
    {
        using var source = SKBitmap.Decode(sourcePng) ?? throw new InvalidOperationException("原图无法解码");
        using var cutout = SKBitmap.Decode(cutoutSourcePng ?? cutoutPng) ?? throw new InvalidOperationException("抠图无法解码");
        using var background = SKBitmap.Decode(backgroundPng) ?? throw new InvalidOperationException("结果底图无法解码");

        const int gutter = 8;
        const int labelH = 22;
        var cellSize = CellFor(2, 2, viewMaxEdge, gutter, labelH);
        var width = GridWidth(2, cellSize, gutter);
        var height = GridHeight(2, cellSize, labelH, gutter);

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建对比图画布失败");
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(32, 32, 32, 255));

        using var font = new SKFont(CjkTypeface, 14);
        using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var infos = new List<PanelInfo>();

        // ① 输入裁片（这次尝试送进工作流的底图；上层已拿走后的样子）
        var srcClamped = sourceRect.ClampTo(source.Width, source.Height);
        var s1 = DrawCell(canvas, 0, "① 输入裁片", source, srcClamped, cellSize, labelH, gutter, font, textPaint);
        infos.Add(new PanelInfo(1, "输入裁片", srcClamped ?? sourceRect, s1));

        // ② 抠图结果（棋盘格底，让透明看得见）
        using (var cutOver = OverChecker(cutout))
        {
            var cutBox = new BboxMask.Box(0, 0, cutout.Width, cutout.Height);
            var s2 = DrawCell(canvas, 1, "② 抠图结果", cutOver, cutBox, cellSize, labelH, gutter, font, textPaint);
            infos.Add(new PanelInfo(2, "抠图结果（棋盘格底）", cutBox, s2));
        }

        // ③ 透明通道（灰度）
        using (var alpha = AlphaAsGrayscale(cutoutSourcePng != null ? SKBitmap.Decode(cutoutSourcePng)! : cutout))
        {
            var alphaBox = new BboxMask.Box(0, 0, alpha.Width, alpha.Height);
            var s3 = DrawCell(canvas, 2, "③ 透明通道（白=不透明）", alpha, alphaBox, cellSize, labelH, gutter, font, textPaint);
            infos.Add(new PanelInfo(3, "透明通道", alphaBox, s3));
        }

        // ④ 移除后的底图裁片（同一矩形）
        var bgClamped = backgroundRect.ClampTo(background.Width, background.Height);
        var s4 = DrawCell(canvas, 3, $"④ 移除后的底图（{backgroundSource}）", background, bgClamped, cellSize, labelH, gutter, font, textPaint);
        infos.Add(new PanelInfo(4, $"移除后的底图裁片（{backgroundSource}）", bgClamped ?? backgroundRect, s4));

        return new ViewResult(Encode(surface), width, height, infos);
    }

    // ─────────────────────────── 文字对比 ───────────────────────────

    /// <summary>
    /// text 模式：原图该处裁片与文字控件渲染结果并排（文字对齐用）。
    /// </summary>
    public static ViewResult TextCompare(byte[] sourcePng, BboxMask.Box sourceRect, byte[] renderedTextPng, int viewMaxEdge)
    {
        using var source = SKBitmap.Decode(sourcePng) ?? throw new InvalidOperationException("原图无法解码");
        using var rendered = SKBitmap.Decode(renderedTextPng) ?? throw new InvalidOperationException("文字渲染结果无法解码");

        const int gutter = 8;
        const int labelH = 22;
        var cellSize = CellFor(2, 1, viewMaxEdge, gutter, labelH);
        var width = GridWidth(2, cellSize, gutter);
        var height = GridHeight(1, cellSize, labelH, gutter);

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建文字对比画布失败");
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(32, 32, 32, 255));

        using var font = new SKFont(CjkTypeface, 14);
        using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };

        var srcClamped = sourceRect.ClampTo(source.Width, source.Height);
        var s1 = DrawCell(canvas, 0, "① 原图文字", source, srcClamped, cellSize, labelH, gutter, font, textPaint);
        using var renderedOver = OverChecker(rendered);
        var renderedBox = new BboxMask.Box(0, 0, rendered.Width, rendered.Height);
        var s2 = DrawCell(canvas, 1, "② 文字控件渲染", renderedOver, renderedBox, cellSize, labelH, gutter, font, textPaint);

        return new ViewResult(Encode(surface), width, height, new[]
        {
            new PanelInfo(1, "原图文字", srcClamped ?? sourceRect, s1),
            new PanelInfo(2, "文字控件渲染", renderedBox, s2),
        });
    }

    // ─────────────────────────── 叠回对比 ───────────────────────────

    /// <summary>
    /// recompose 模式：全部图层叠回的效果与原图并排（可指定区域，都传整幅）。**必须含原图**——
    /// 没有参照的叠回图判断不了"像不像"。
    /// </summary>
    public static ViewResult Recompose(byte[] sourcePng, byte[] compositedPng, int viewMaxEdge)
    {
        using var source = SKBitmap.Decode(sourcePng) ?? throw new InvalidOperationException("原图无法解码");
        using var composited = SKBitmap.Decode(compositedPng) ?? throw new InvalidOperationException("合成结果无法解码");

        const int gutter = 8;
        const int labelH = 22;
        var cellW = Math.Max(64, Math.Min(viewMaxEdge / 2 - gutter * 3, source.Width));
        var scale = (double)cellW / Math.Max(1, Math.Max(source.Width, composited.Width));
        var cellH = (int)Math.Round(Math.Max(source.Height, composited.Height) * scale);
        cellH = Math.Max(64, Math.Min(cellH, viewMaxEdge - labelH - gutter * 3));
        cellW = Math.Max(64, Math.Min(cellW, viewMaxEdge / 2 - gutter * 3));

        var width = 2 * (cellW + gutter) + gutter;
        var height = cellH + labelH + 2 * gutter;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建叠回对比画布失败");
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(32, 32, 32, 255));

        using var font = new SKFont(CjkTypeface, 14);
        using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

        void DrawPane(int col, string label, SKBitmap bmp)
        {
            var x = gutter + col * (cellW + gutter);
            canvas.DrawText(label, x, gutter + 16, font, textPaint);
            var s = Math.Min((double)cellW / bmp.Width, (double)cellH / bmp.Height);
            var dw = (int)Math.Round(bmp.Width * s);
            var dh = (int)Math.Round(bmp.Height * s);
            var dx = x + (cellW - dw) / 2f;
            var dy = gutter + labelH + (cellH - dh) / 2f;
            canvas.DrawBitmap(bmp, new SKRect(0, 0, bmp.Width, bmp.Height),
                new SKRect(dx, dy, dx + dw, dy + dh), sampling);
        }

        DrawPane(0, "① 图层叠回", composited);
        DrawPane(1, "② 原图", source);

        return new ViewResult(Encode(surface), width, height, new[]
        {
            new PanelInfo(1, "图层叠回", new BboxMask.Box(0, 0, composited.Width, composited.Height), scale),
            new PanelInfo(2, "原图", new BboxMask.Box(0, 0, source.Width, source.Height), scale),
        })
        {
            RemainingPages = 0,
        };
    }

    // ─────────────────────────── 切片重绘（线路三）看图 ───────────────────────────

    /// <summary>
    /// 切片重绘的**返回图**：整张按原尺寸看，叠加每件元素的区域框与序号。
    /// 用途是查「模型有没有越界、区域间有没有脏东西、区域位置有没有乱」——这些在逐件裁片里看不出来。
    /// 框按返回图与声明的表尺寸比例换算（模型改尺寸也不画错位）。
    /// 区域大小随元素自适应（不是等分网格），所以框大小各不相同。
    /// </summary>
    public static ViewResult SheetGrid(byte[] returnedPng, SheetRedraw.Layout layout, int viewMaxEdge)
    {
        using var sheet = SKBitmap.Decode(returnedPng)
            ?? throw new InvalidOperationException("切片重绘返回图无法解码");
        var (dw, dh, scale) = Fit(sheet.Width, sheet.Height, viewMaxEdge);

        using var surface = SKSurface.Create(new SKImageInfo(dw, dh, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建返回图视图失败");
        var canvas = surface.Canvas;
        // 透明区画棋盘格：模型没画东西的地方要能一眼看出来（不是黑色）。
        using (var checker = Checkerboard(Math.Max(1, dw), Math.Max(1, dh)))
            canvas.DrawBitmap(checker, 0, 0);
        canvas.DrawBitmap(sheet, new SKRect(0, 0, sheet.Width, sheet.Height), new SKRect(0, 0, dw, dh),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));

        var kx = sheet.Width / (double)Math.Max(1, layout.SheetW);
        var ky = sheet.Height / (double)Math.Max(1, layout.SheetH);
        using var line = new SKPaint { Color = new SKColor(255, 210, 0, 220), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1f, (float)scale * 2) };
        using var font = new SKFont(CjkTypeface, Math.Max(10, (float)(12 * Math.Max(scale, 1))));
        using var textPaint = new SKPaint { Color = new SKColor(255, 235, 120, 255), IsAntialias = true };

        foreach (var p in layout.Placements)
        {
            var r = new SKRect(
                (float)(p.Slot.X * kx * scale), (float)(p.Slot.Y * ky * scale),
                (float)(p.Slot.Right * kx * scale), (float)(p.Slot.Bottom * ky * scale));
            canvas.DrawRect(r, line);
            canvas.DrawText($"#{p.Index + 1}", r.Left + 4, r.Top + font.Size + 2, font, textPaint);
        }

        return new ViewResult(Encode(surface), dw, dh, new[]
        {
            new PanelInfo(1, "返回图（叠区域框）", new BboxMask.Box(0, 0, sheet.Width, sheet.Height), scale),
        });
    }

    /// <summary>逐格产物拼图的结果：画出去了哪些格（标签原文，供「看过」判定）。</summary>
    public sealed record CellGridResult(ViewResult Sheet, IReadOnlyList<string> ShownLabels, int RemainingPages);

    /// <summary>
    /// 把一批**各自独立**的 PNG（每格切回产物，尺寸各不相同）拼成 4×4 网格，每格上方标格号与元素名。
    /// 与 <see cref="Crops"/> 的区别：那个是在同一张源图上按框裁；这里每张图各自是一份完整产物。
    /// 分页口径与 crops 一致：每页 32 张（2 张网格）、每张网格 16 格。
    /// </summary>
    public static CellGridResult CellGrid(IReadOnlyList<(string Label, byte[] Png)> cells, int viewMaxEdge, int page = 0)
    {
        if (cells.Count == 0) throw new InvalidOperationException("没有可拼的格子图");
        var totalPages = (int)Math.Ceiling(cells.Count / (double)CropsPerCall);
        if (page < 0 || page >= totalPages)
            throw new InvalidOperationException($"页码 {page} 超出范围（共 {totalPages} 页）");

        var maxEdge = Math.Min(viewMaxEdge, SheetMaxEdge);
        var pageStart = page * CropsPerCall;
        var pageItems = cells.Skip(pageStart).Take(CropsPerCall).ToList();
        var shown = new List<string>();

        // 页内可能超过 16 格：按 16 一页拆成多张网格图。这里只出第一张（与 crops 一致：一次调用返回这一页的网格）。
        var slice = pageItems.Take(CropsPerSheet).ToList();
        var n = slice.Count;
        var cols = n == CropsPerSheet ? 4 : (int)Math.Ceiling(Math.Sqrt(n));
        var rows = (n + cols - 1) / cols;
        const int gutter = 8;
        const int labelH = 22;
        var cellSize = CellFor(cols, rows, maxEdge, gutter, labelH);
        var width = GridWidth(cols, cellSize, gutter);
        var height = GridHeight(rows, cellSize, labelH, gutter);

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            ?? throw new InvalidOperationException("创建切片拼图失败");
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(32, 32, 32, 255));

        using var font = new SKFont(CjkTypeface, 14);
        using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var infos = new List<PanelInfo>();

        for (var i = 0; i < n; i++)
        {
            var (label, pngBytes) = slice[i];
            var col = i % cols;
            var row = i / cols;
            var cellX = gutter + col * (cellSize + gutter);
            var cellY = gutter + row * (cellSize + labelH + gutter);
            canvas.DrawText(label, cellX, cellY + 16, font, textPaint);
            shown.Add(label);

            using var item = SKBitmap.Decode(pngBytes);
            if (item == null) continue;
            var (dw, dh, scale) = FitInto(item.Width, item.Height, cellSize, cellSize);
            var dx = cellX + (cellSize - dw) / 2f;
            var dy = cellY + labelH + (cellSize - dh) / 2f;
            // 透明底画棋盘格（聊天附图通道会转 JPEG，alpha 会丢）。
            using (var checker = Checkerboard(Math.Max(1, dw), Math.Max(1, dh)))
                canvas.DrawBitmap(checker, dx, dy);
            canvas.DrawBitmap(item, new SKRect(0, 0, item.Width, item.Height),
                new SKRect(dx, dy, dx + dw, dy + dh), SamplingFor(scale));
            infos.Add(new PanelInfo(i + 1, label, new BboxMask.Box(0, 0, item.Width, item.Height), scale));
        }

        return new CellGridResult(new ViewResult(Encode(surface), width, height, infos),
            shown, Math.Max(0, totalPages - page - 1));
    }

    // ─────────────────────────── 内部工具 ───────────────────────────

    /// <summary>
    /// 第 index 格：2 列网格（列 = index % 2，行 = index / 2）。裁片等比放大/缩小到格内并居中。
    /// 返回实际绘制比例——调用方原样记进 PanelInfo.Scale，说明与图上一致（不另算）。
    /// </summary>
    static double DrawCell(SKCanvas canvas, int index, string label, SKBitmap bmp, BboxMask.Box? box,
        int cellSize, int labelH, int gutter, SKFont font, SKPaint textPaint)
    {
        var cellX = gutter + (index % 2) * (cellSize + gutter);
        var cellY = gutter + (index / 2) * (cellSize + labelH + gutter);
        canvas.DrawText(label, cellX, cellY + 16, font, textPaint);
        if (box is not { } b) return 1;
        var (dw, dh, scale) = FitInto(b.W, b.H, cellSize, cellSize);
        var dx = cellX + (cellSize - dw) / 2f;
        var dy = cellY + labelH + (cellSize - dh) / 2f;
        canvas.DrawBitmap(bmp, new SKRect(b.X, b.Y, b.Right, b.Bottom), new SKRect(dx, dy, dx + dw, dy + dh), SamplingFor(scale));
        return scale;
    }

    /// <summary>网格总宽（cols 列，每格 cell 宽，格间与两侧留 gutter）。</summary>
    static int GridWidth(int cols, int cell, int gutter) => cols * (cell + gutter) + gutter;

    /// <summary>网格总高（rows 行，每格 = 标签 labelH + 图 cell，格间与上下留 gutter）。</summary>
    static int GridHeight(int rows, int cell, int labelH, int gutter) => rows * (cell + labelH + gutter) + gutter;

    /// <summary>
    /// 格子边长：宽、高两向都不超过 viewMaxEdge（先扣掉留白与每行标签），取较小者；下限 64。
    /// viewMaxEdge 是整张图长边的上限，格子大小由它反推，不靠固定除数。
    /// </summary>
    static int CellFor(int cols, int rows, int viewMaxEdge, int gutter, int labelH)
    {
        var byWidth = (viewMaxEdge - gutter * (cols + 1)) / cols;
        var byHeight = (viewMaxEdge - gutter - rows * (labelH + gutter)) / rows;
        return Math.Max(64, Math.Min(byWidth, byHeight));
    }

    /// <summary>
    /// 采样：放大用最近邻——像素艺术放大后要看清每个真实像素的边界（判断裁片范围对不对），
    /// 线性插值会把边界糊成渐变、误导判断；缩小用线性+mipmap 防锯齿。
    /// </summary>
    static SKSamplingOptions SamplingFor(double scale) => scale > 1
        ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
        : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>整图缩到长边不超过 maxEdge（不放大）；返回 (w,h,scale)。</summary>
    static (int W, int H, double Scale) Fit(int w, int h, int maxEdge)
    {
        if (maxEdge <= 0 || (w <= maxEdge && h <= maxEdge)) return (w, h, 1);
        var scale = (double)maxEdge / Math.Max(w, h);
        return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)), scale);
    }

    /// <summary>
    /// 区域放大：长边拉到 maxEdge（区域本身比 maxEdge 大时等同缩小），倍数封顶 MaxCropZoom。
    /// 例：30×30 区域、maxEdge 2048 → 8 倍 = 240×240（不会放到 2048）。返回 (w,h,scale)。
    /// </summary>
    static (int W, int H, double Scale) ZoomRegion(int w, int h, int maxEdge)
    {
        if (maxEdge <= 0) return (w, h, 1);
        var scale = Math.Min(MaxCropZoom, (double)maxEdge / Math.Max(w, h));
        return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)), scale);
    }

    /// <summary>裁片放大的上限倍数：再大只是糊，不增加可判断的信息。区域放大复用同一上限。</summary>
    const double MaxCropZoom = 8;

    /// <summary>
    /// 能画中文的字体：SKTypeface.Default 在无中文字形的环境里全是方块。启动后取一次复用（静态，不释放）。
    /// 取不到（宿主无任何 CJK 字体）退回 Default，字会是方块，但不崩。
    /// </summary>
    static readonly SKTypeface CjkTypeface = SKFontManager.Default.MatchCharacter('中') ?? SKTypeface.Default;

    /// <summary>
    /// 裁片等比放大到填满格子，上限 MaxCropZoom 倍；比格子小则缩小。返回 (w,h,scale)，
    /// scale 即实际绘制比例（PanelInfo 只报它，不另算）。
    /// </summary>
    static (int W, int H, double Scale) FitInto(int w, int h, int maxW, int maxH)
    {
        if (w <= 0 || h <= 0) return (1, 1, 1);
        var scale = Math.Min(MaxCropZoom, Math.Min((double)maxW / w, (double)maxH / h));
        return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)), scale);
    }

    static SKColor StateColor(string? state) => state switch
    {
        "done" => new SKColor(76, 201, 96, 255),
        "abandoned" => new SKColor(230, 70, 70, 255),
        "running" => new SKColor(70, 150, 230, 255),
        _ => new SKColor(160, 160, 160, 255),
    };

    static byte[] Encode(SKSurface surface)
    {
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("出图编码失败");
        return data.ToArray();
    }
}
