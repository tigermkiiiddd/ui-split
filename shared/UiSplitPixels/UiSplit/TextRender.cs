using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 文字控件渲染（**唯一渲染处**）：文字属性 → 透明背景位图 PNG。
/// 层里存的是这张位图 + 属性；前端合成把它当普通位图层画——所以 agent 对比时看到的
/// 与人打开编辑器时看到的必然是同一张渲染结果（§4.3「文字由后端统一渲染」）。
///
/// 范围克制（需求稿 §6）：只还原 大小、间距、接近的字体、透明、粗斜、对齐，以及四种效果
/// （填充 / 描边 / 外发光 / 投影；填充与描边可为纯色或线性渐变），不做完整排版系统。
///
/// 绘制顺序：投影 → 外发光 → 描边 → 填充。效果会向四周外扩，位图四周留出 <see cref="RenderResult.Margin"/>
/// 像素；文字本体的位置不随外扩变化（层的 x/y 指「无外扩时的位图原点」，落层时 x = 锚点 − Margin）。
/// </summary>
public static class TextRender
{
    /// <summary>画笔（填充与描边共用同一结构）：纯色，或线性渐变。</summary>
    public sealed record PaintSpec
    {
        /// <summary>solid（纯色，用 color）| linear（线性渐变，用 angle + stops）。</summary>
        public string Type { get; init; } = "solid";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Color { get; init; }
        /// <summary>渐变角度（度），屏幕坐标：0=从左到右，90=从上到下。缺省 90。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? Angle { get; init; }
        /// <summary>渐变色段（至少两段，offset 0..1 递增）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<GradientStop>? Stops { get; init; }
    }

    public sealed record GradientStop
    {
        public double Offset { get; init; }
        public string Color { get; init; } = "";
    }

    /// <summary>描边：宽度（px，0 = 无描边）+ 画笔（缺省纯黑）。</summary>
    public sealed record StrokeSpec
    {
        public double Width { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PaintSpec? Fill { get; init; }
    }

    /// <summary>外发光：颜色、大小（模糊半径 px，0 = 关）、不透明度 0..1。</summary>
    public sealed record GlowSpec
    {
        public string Color { get; init; } = "#FFFFFF";
        public double Size { get; init; }
        public double Opacity { get; init; } = 1;
    }

    /// <summary>投影：颜色、x/y 偏移（px）、模糊半径（px，0 = 硬投影）、不透明度 0..1。</summary>
    public sealed record ShadowSpec
    {
        public string Color { get; init; } = "#000000";
        public double OffsetX { get; init; }
        public double OffsetY { get; init; }
        public double Blur { get; init; }
        public double Opacity { get; init; } = 1;
    }

    /// <summary>文字框（画布像素）：x/y 为框左上角；w/h 为 null = 按墨迹尺寸（框即字，对齐无效果）。</summary>
    public sealed record TextFrame(double X, double Y, double? W, double? H);

    /// <summary>墨迹外接框（位图坐标，像素）：笔画实际占据的矩形（不含效果外扩与 pad）。</summary>
    public sealed record InkRect(double X, double Y, double W, double H);

    /// <summary>超框报告：墨迹与框的尺寸（像素），以及四个方向超出框的像素（0 = 不超）。</summary>
    public sealed record TextFit(double InkW, double InkH, double BoxW, double BoxH,
        double OverLeft, double OverRight, double OverTop, double OverBottom);

    /// <summary>放置结果：层 x/y（位图原点，整数画布像素）与超框报告。</summary>
    public sealed record TextPlacement(int LayerX, int LayerY, TextFit Fit);

    public sealed record Request
    {
        public string Content { get; init; } = "";
        /// <summary>系统字体族名或用户上传字体名（&lt;root&gt;/assets/fonts/&lt;名&gt;.*）。空 = 默认字体。</summary>
        public string? Font { get; init; }
        /// <summary>字号（像素 = SKFont size，不等于框高）。必填：0 = 未给，拒绝渲染（不自动定字号）。</summary>
        public double FontSize { get; init; }
        /// <summary>填充；null = 纯白。</summary>
        public PaintSpec? Fill { get; init; }
        /// <summary>描边；null 或宽度 0 = 无描边。</summary>
        public StrokeSpec? Stroke { get; init; }
        /// <summary>外发光；null 或大小 0 = 无。</summary>
        public GlowSpec? Glow { get; init; }
        /// <summary>投影；null 或不透明度 0 = 无。</summary>
        public ShadowSpec? Shadow { get; init; }
        public bool Bold { get; init; }
        public bool Italic { get; init; }
        /// <summary>字距（em；0=默认，正=松，负=紧）。</summary>
        public double LetterSpacing { get; init; }
        /// <summary>行距（倍数；1=单行紧贴，常规 1.2~1.5）。</summary>
        public double LineHeight { get; init; } = 1.3;
        /// <summary>left / center / right：墨迹相对文字框的水平对齐；多行时同时是行与行之间的对齐。</summary>
        public string HAlign { get; init; } = "left";
        /// <summary>top / middle / bottom：墨迹相对文字框的垂直对齐（按笔画边缘，不按行框）。</summary>
        public string VAlign { get; init; } = "top";
        public double Opacity { get; init; } = 1;
    }

    /// <summary>
    /// 渲染结果。Margin = 位图四周各向外扩的像素（效果外扩；无效果为 0）。
    /// Ink = 墨迹外接框在位图内的位置尺寸（笔画实际边缘；多行 = 所有行墨迹的外接框）。
    /// 放置到画布上由 <see cref="Place"/> 按文字框与对齐决定，不在这里定位。
    /// </summary>
    public sealed record RenderResult(byte[] Png, int Width, int Height, int Margin, InkRect Ink);

    public static readonly string[] HAligns = { "left", "center", "right" };
    public static readonly string[] VAligns = { "top", "middle", "bottom" };
    public static readonly string[] PaintTypes = { "solid", "linear" };

    /// <summary>用户上传字体的扩展名（&lt;项目根&gt;/assets/fonts/）。</summary>
    public static readonly string[] FontFileExts = { ".ttf", ".otf", ".ttc", ".woff2" };

    /// <summary>
    /// 字体清单（**单一实现**，HTTP GET /api/fonts 与 agent 工具 ui_split_fonts 共用）：
    /// 系统字体族名 + &lt;projectRoot&gt;/assets/fonts/ 下用户上传的字体名（不含扩展名）。projectRoot 为空只给系统字体。
    /// </summary>
    public static (List<string> SystemFonts, List<string> UserFonts) ListFonts(string? projectRoot)
    {
        var systemFonts = SKFontManager.Default.FontFamilies.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var userFonts = new List<string>();
        if (!string.IsNullOrEmpty(projectRoot))
        {
            var dir = System.IO.Path.Combine(projectRoot, "assets", "fonts");
            if (System.IO.Directory.Exists(dir))
                userFonts = System.IO.Directory.EnumerateFiles(dir)
                    .Where(f => FontFileExts.Contains(System.IO.Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .Select(f => System.IO.Path.GetFileNameWithoutExtension(f) ?? "")
                    .Where(n => n.Length > 0)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
        }
        return (systemFonts, userFonts);
    }

    const double MaxStrokeWidth = 200;
    const double MaxGlowSize = 200;
    const double MaxShadowBlur = 200;
    const double MaxShadowOffset = 512;

    /// <summary>渲染。resolveUserFont(字体名) 返回字体文件字节（用户上传的）；null = 按 system 族名找。</summary>
    public static RenderResult Render(Request r, Func<string, byte[]?>? resolveUserFont)
    {
        if (string.IsNullOrWhiteSpace(r.Content))
            throw Bad("文字内容必填（空内容渲染不出东西）");
        if (!double.IsFinite(r.FontSize) || r.FontSize <= 0)
            throw Bad("字号必填：手动给定像素字号（大写字母/汉字高度为参照），不自动定字号");
        if (r.FontSize > 512)
            throw Bad($"字号非法: {r.FontSize}（1..512）");
        if (!HAligns.Contains(r.HAlign))
            throw Bad($"水平对齐非法: '{r.HAlign}'（{string.Join("/", HAligns)}）");
        if (!VAligns.Contains(r.VAlign))
            throw Bad($"垂直对齐非法: '{r.VAlign}'（{string.Join("/", VAligns)}）");
        var opacity = Math.Clamp(r.Opacity, 0, 1);
        if (opacity <= 0)
            throw Bad("不透明度必须大于 0（全透明渲染不出东西）");

        var fill = r.Fill ?? new PaintSpec { Type = "solid", Color = "#FFFFFF" };
        ValidatePaint(fill, "填充");
        var stroke = ResolveStroke(r.Stroke);
        var glow = ResolveGlow(r.Glow, opacity);
        var shadow = ResolveShadow(r.Shadow, opacity);

        // 外扩：描边取全宽（含尖角 miter），发光与投影取 3σ 覆盖（σ = 半径/2）加偏移。
        double ext = 0;
        if (stroke != null) ext = Math.Max(ext, stroke.Width);
        if (glow != null) ext = Math.Max(ext, glow.Size * 1.5);
        if (shadow != null) ext = Math.Max(ext, shadow.Blur * 1.5 + Math.Max(Math.Abs(shadow.Dx), Math.Abs(shadow.Dy)));
        var margin = (int)Math.Ceiling(ext);

        using var typeface = ResolveTypeface(r.Font, r.Content, resolveUserFont)
            ?? throw Bad($"字体找不到: '{r.Font}'（系统字体与用户上传字体里都没有；agent 先调 ui_split_fonts 看可用清单，界面见字体下拉）");
        using var font = new SKFont(typeface, (float)r.FontSize)
        {
            // 粗体/斜体统一用合成（Embolden/SkewX）：不依赖字体文件自带粗斜档，行为可预期。
            Embolden = r.Bold,
            SkewX = r.Italic ? -0.25f : 0f,
        };

        var lines = r.Content.Replace("\r\n", "\n").Split('\n');
        var spacing = (float)(r.LetterSpacing * r.FontSize);
        var lineH = r.FontSize * Math.Max(0.8, r.LineHeight);
        // pad/margin 取整：墨迹左上角落在整数像素上，放置时层坐标才能整数对齐、不引入亚像素漂移。
        var pad = Math.Ceiling(Math.Max(4, r.FontSize * 0.15));
        var m = (double)margin;
        var skewX = r.Italic ? -0.25 : 0;
        var embolden = r.Bold ? r.FontSize / 48 : 0;

        // 1) 逐行量墨迹（笔画实际外接框，相对笔尖起点与基线）。没有墨迹的行（空行）不参与块尺寸。
        var inks = lines.Select(l => MeasureLineInk(font, l, spacing, skewX, embolden)).ToList();
        if (!inks.Any(k => k.HasInk))
            throw Bad("文字没有可见笔画（字体里找不到这些字的字形）");
        // 2) 块墨迹宽 = 最宽行的墨迹宽；行内水平位置按 hAlign 对齐墨迹本身（不按字宽、不按行框）。
        var blockW = inks.Where(k => k.HasInk).Max(k => k.Right - k.Left);
        // 3) 块墨迹高 = 所有行墨迹的上下外接（第 i 行基线 = i * lineH）。消除行框顶部留白：墨迹顶即块顶。
        var blockTop = double.MaxValue;
        var blockBottom = double.MinValue;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!inks[i].HasInk) continue;
            blockTop = Math.Min(blockTop, i * lineH + inks[i].Top);
            blockBottom = Math.Max(blockBottom, i * lineH + inks[i].Bottom);
        }
        var blockH = blockBottom - blockTop;

        // 4) 位图：墨迹块左上角落在 (m+pad, m+pad)；四周留效果外扩 + 抗锯齿余量。
        var inkX = m + pad;
        var inkY = m + pad;
        var width = (int)Math.Ceiling(blockW + inkX * 2);
        var height = (int)Math.Ceiling(blockH + inkY * 2);
        var ink = new InkRect(inkX, inkY, blockW, blockH);
        var block = new SKRect((float)inkX, (float)inkY, (float)(inkX + blockW), (float)(inkY + blockH));

        var originX = inkX;
        var originY = inkY - blockTop;
        var layout = new List<PlacedLine>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            var lw = inks[i].HasInk ? inks[i].Right - inks[i].Left : 0;
            var off = r.HAlign switch
            {
                "center" => (blockW - lw) / 2,
                "right" => blockW - lw,
                _ => 0,
            };
            // 笔尖起点 = 行墨迹左缘对齐到 off（墨迹本身对齐，不是字宽对齐）。
            var penX = originX + off - (inks[i].HasInk ? inks[i].Left : 0);
            layout.Add(new PlacedLine(lines[i], (float)penX, (float)(originY + i * lineH)));
        }

        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);

        // 绘制顺序：投影 → 外发光 → 描边 → 填充（每一层先画完所有行，描边不会被后一个字的填充盖住）。
        if (shadow != null)
        {
            using var blur = BlurFilter(shadow.Blur);
            using var paint = new SKPaint { Color = shadow.Color, IsAntialias = true, MaskFilter = blur };
            DrawLines(canvas, font, layout, spacing, paint, (float)shadow.Dx, (float)shadow.Dy);
        }
        if (glow != null)
        {
            using var blur = BlurFilter(glow.Size);
            using var paint = new SKPaint { Color = glow.Color, IsAntialias = true, MaskFilter = blur };
            DrawLines(canvas, font, layout, spacing, paint, 0, 0);
        }
        if (stroke != null)
        {
            using var shader = BuildShader(stroke.Paint, block, opacity);
            using var paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)stroke.Width,
                Color = SolidColorOf(stroke.Paint, opacity),
                Shader = shader,
                IsAntialias = true,
            };
            DrawLines(canvas, font, layout, spacing, paint, 0, 0);
        }
        {
            using var shader = BuildShader(fill, block, opacity);
            using var paint = new SKPaint
            {
                Style = SKPaintStyle.Fill,
                Color = SolidColorOf(fill, opacity),
                Shader = shader,
                IsAntialias = true,
            };
            DrawLines(canvas, font, layout, spacing, paint, 0, 0);
        }

        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw Bad("文字渲染编码失败");
        return new RenderResult(data.ToArray(), width, height, margin, ink);
    }

    /// <summary>
    /// 把渲染结果放到文字框里：墨迹（不是字体行框）按 hAlign/vAlign 对齐到框的对应位置，
    /// 返回层 x/y（位图原点）与超框报告。框的 W/H 为 null 时取墨迹尺寸。不缩放、不自动调字号。
    /// 超框：墨迹在某方向超出框边的像素数（0 = 不超）；居中对齐时可能两侧同时超出。
    /// </summary>
    public static TextPlacement Place(RenderResult r, TextFrame box, string hAlign, string vAlign)
    {
        if (!HAligns.Contains(hAlign))
            throw Bad($"水平对齐非法: '{hAlign}'（{string.Join("/", HAligns)}）");
        if (!VAligns.Contains(vAlign))
            throw Bad($"垂直对齐非法: '{vAlign}'（{string.Join("/", VAligns)}）");
        if (!double.IsFinite(box.X) || !double.IsFinite(box.Y))
            throw Bad($"文字框位置非法: ({box.X}, {box.Y})");
        var ink = r.Ink;
        var bw = box.W ?? ink.W;
        var bh = box.H ?? ink.H;
        if (!double.IsFinite(bw) || !double.IsFinite(bh) || bw < 0 || bh < 0)
            throw Bad($"文字框宽高非法: {bw}×{bh}（≥0）");

        var left = hAlign switch
        {
            "center" => box.X + (bw - ink.W) / 2,
            "right" => box.X + bw - ink.W,
            _ => box.X,
        };
        var top = vAlign switch
        {
            "middle" => box.Y + (bh - ink.H) / 2,
            "bottom" => box.Y + bh - ink.H,
            _ => box.Y,
        };
        left = Math.Round(left);
        top = Math.Round(top);

        var fit = new TextFit(
            Round1(ink.W), Round1(ink.H), Round1(bw), Round1(bh),
            Round1(Math.Max(0, box.X - left)),
            Round1(Math.Max(0, left + ink.W - (box.X + bw))),
            Round1(Math.Max(0, box.Y - top)),
            Round1(Math.Max(0, top + ink.H - (box.Y + bh))));
        // 墨迹原点在位图内 = (ink.X, ink.Y)（整数）；层原点 = 墨迹画布位置 − 墨迹位图位置。
        return new TextPlacement((int)(left - ink.X), (int)(top - ink.Y), fit);
    }

    static double Round1(double v) => Math.Round(v, 1);

    sealed record PlacedLine(string Text, float X, float Baseline);

    /// <summary>一行的墨迹外接框（相对笔尖起点 x=0、基线 y=0；y 向下为正）。</summary>
    sealed record LineInk(bool HasInk, double Left, double Right, double Top, double Bottom);

    /// <summary>
    /// 一行墨迹外接框：逐字取字形 bounds 并按笔尖步进（advance + 字距）平移后取并集。
    /// 斜体：SkewX 使顶/底两端横向偏移，四个角点都算进去；粗体：合成加粗的外扩按 embolden 补上。
    /// </summary>
    static LineInk MeasureLineInk(SKFont font, string line, float spacing, double skewX, double embolden)
    {
        var has = false;
        double left = 0, right = 0, top = 0, bottom = 0;
        double pen = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line.Substring(i, 1);
            var adv = font.MeasureText(ch, out var gb);
            if (gb.Width > 0 || gb.Height > 0)
            {
                var xs = new[]
                {
                    gb.Left + skewX * gb.Top, gb.Right + skewX * gb.Top,
                    gb.Left + skewX * gb.Bottom, gb.Right + skewX * gb.Bottom,
                };
                var gl = pen + xs.Min() - embolden;
                var gr = pen + xs.Max() + embolden;
                var gt = gb.Top - embolden;
                var gbm = gb.Bottom + embolden;
                if (!has)
                {
                    left = gl; right = gr; top = gt; bottom = gbm;
                    has = true;
                }
                else
                {
                    left = Math.Min(left, gl);
                    right = Math.Max(right, gr);
                    top = Math.Min(top, gt);
                    bottom = Math.Max(bottom, gbm);
                }
            }
            pen += adv + spacing;
        }
        return has ? new LineInk(true, left, right, top, bottom) : new LineInk(false, 0, 0, 0, 0);
    }

    sealed record ResolvedStroke(PaintSpec Paint, double Width);

    sealed record ResolvedGlow(SKColor Color, double Size);

    sealed record ResolvedShadow(SKColor Color, double Dx, double Dy, double Blur);

    static ResolvedStroke? ResolveStroke(StrokeSpec? s)
    {
        if (s == null) return null;
        if (!double.IsFinite(s.Width) || s.Width < 0)
            throw Bad($"描边宽度非法: {s.Width}（≥0，0=无描边）");
        if (s.Width > MaxStrokeWidth)
            throw Bad($"描边宽度过大: {s.Width}（≤{MaxStrokeWidth}）");
        if (s.Width == 0) return null;
        var paint = s.Fill ?? new PaintSpec { Type = "solid", Color = "#000000" };
        ValidatePaint(paint, "描边");
        return new ResolvedStroke(paint, s.Width);
    }

    static ResolvedGlow? ResolveGlow(GlowSpec? g, double opacity)
    {
        if (g == null) return null;
        if (!double.IsFinite(g.Size) || g.Size < 0)
            throw Bad($"外发光大小非法: {g.Size}（≥0，0=关）");
        if (g.Size > MaxGlowSize)
            throw Bad($"外发光大小过大: {g.Size}（≤{MaxGlowSize}）");
        if (!double.IsFinite(g.Opacity) || g.Opacity < 0 || g.Opacity > 1)
            throw Bad($"外发光不透明度非法: {g.Opacity}（0..1）");
        if (g.Size == 0 || g.Opacity == 0) return null;
        return new ResolvedGlow(WithOpacity(ParseColor(g.Color, "外发光颜色"), g.Opacity * opacity), g.Size);
    }

    static ResolvedShadow? ResolveShadow(ShadowSpec? s, double opacity)
    {
        if (s == null) return null;
        if (!double.IsFinite(s.Blur) || s.Blur < 0 || s.Blur > MaxShadowBlur)
            throw Bad($"投影模糊半径非法: {s.Blur}（0..{MaxShadowBlur}）");
        if (!double.IsFinite(s.OffsetX) || !double.IsFinite(s.OffsetY)
            || Math.Abs(s.OffsetX) > MaxShadowOffset || Math.Abs(s.OffsetY) > MaxShadowOffset)
            throw Bad($"投影偏移非法: ({s.OffsetX}, {s.OffsetY})（|offset| ≤ {MaxShadowOffset}）");
        if (!double.IsFinite(s.Opacity) || s.Opacity < 0 || s.Opacity > 1)
            throw Bad($"投影不透明度非法: {s.Opacity}（0..1）");
        if (s.Opacity == 0) return null;
        return new ResolvedShadow(WithOpacity(ParseColor(s.Color, "投影颜色"), s.Opacity * opacity), s.OffsetX, s.OffsetY, s.Blur);
    }

    /// <summary>画笔合法性：纯色需可解析颜色；渐变至少两段、位置 0..1 且递增、颜色可解析。</summary>
    static void ValidatePaint(PaintSpec p, string label)
    {
        if (p.Type == "solid")
        {
            if (string.IsNullOrWhiteSpace(p.Color)) throw Bad($"{label}纯色缺少 color（#RRGGBB）");
            ParseColor(p.Color, label + "颜色");
            return;
        }
        if (p.Type != "linear")
            throw Bad($"{label}类型非法: '{p.Type}'（{string.Join("/", PaintTypes)}）");
        if (p.Angle is { } angle && !double.IsFinite(angle))
            throw Bad($"{label}渐变角度非法: {angle}");
        var stops = p.Stops;
        if (stops == null || stops.Count < 2)
            throw Bad($"{label}渐变至少两段颜色（stops 至少 2 段）");
        var prev = -1.0;
        foreach (var s in stops)
        {
            if (!double.IsFinite(s.Offset) || s.Offset < 0 || s.Offset > 1)
                throw Bad($"{label}渐变段位置非法: {s.Offset}（0..1）");
            if (s.Offset < prev)
                throw Bad($"{label}渐变段位置必须递增（{prev} → {s.Offset}）");
            prev = s.Offset;
            ParseColor(s.Color, label + "渐变颜色");
        }
    }

    /// <summary>线性渐变着色器：沿角度方向横跨文字块（投影到块的对角线上）。纯色返回 null。</summary>
    static SKShader? BuildShader(PaintSpec p, SKRect block, double opacity)
    {
        if (p.Type != "linear" || p.Stops == null) return null;
        var rad = (p.Angle ?? 90) * Math.PI / 180;
        var dx = Math.Cos(rad);
        var dy = Math.Sin(rad);
        var half = (Math.Abs(block.Width * dx) + Math.Abs(block.Height * dy)) / 2;
        if (half < 0.5) return null; // 退化（零宽块）：回退到首段颜色的纯色
        var cx = block.MidX;
        var cy = block.MidY;
        var start = new SKPoint((float)(cx - dx * half), (float)(cy - dy * half));
        var end = new SKPoint((float)(cx + dx * half), (float)(cy + dy * half));
        var colors = p.Stops.Select(s => WithOpacity(ParseColor(s.Color, "渐变颜色"), opacity)).ToArray();
        var positions = p.Stops.Select(s => (float)s.Offset).ToArray();
        return SKShader.CreateLinearGradient(start, end, colors, positions, SKShaderTileMode.Clamp);
    }

    /// <summary>纯色取值；渐变的回退色（无着色器时）取首段。</summary>
    static SKColor SolidColorOf(PaintSpec p, double opacity)
    {
        var css = p.Type == "linear" ? p.Stops![0].Color : p.Color!;
        return WithOpacity(ParseColor(css, "颜色"), opacity);
    }

    static SKMaskFilter? BlurFilter(double radius)
        => radius > 0 ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)(radius / 2)) : null;

    static void DrawLines(SKCanvas canvas, SKFont font, List<PlacedLine> layout, float spacing, SKPaint paint, float dx, float dy)
    {
        foreach (var ln in layout)
            DrawLine(canvas, font, ln.Text, ln.X + dx, ln.Baseline + dy, spacing, paint);
    }

    static void DrawLine(SKCanvas canvas, SKFont font, string line, float x, float baseline, float spacing, SKPaint paint)
    {
        var cx = x;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line.Substring(i, 1);
            canvas.DrawText(ch, cx, baseline, font, paint);
            cx += font.MeasureText(ch) + spacing;
        }
    }

    static SKColor WithOpacity(SKColor c, double a)
        => c.WithAlpha((byte)Math.Round(c.Alpha * Math.Clamp(a, 0, 1)));

    static SKTypeface? ResolveTypeface(string? fontName, string content, Func<string, byte[]?>? resolveUserFont)
    {
        if (!string.IsNullOrWhiteSpace(fontName))
        {
            var userBytes = resolveUserFont?.Invoke(fontName);
            if (userBytes != null)
                return SKTypeface.FromData(SKData.CreateCopy(userBytes));
            // 用户名带扩展名也找不到字节 → 按 system 族名兜一层（MatchFamily 找不到时返回 null，如实报）。
            var matched = SKFontManager.Default.MatchFamily(fontName);
            if (matched != null) return matched;
            // 族名精确匹配失败（MatchFamily 做模糊）：模型挑的字体名不一定逐字命中，渲染出来不像
            // 它自己会在对比里看到——不在这里猜第二字体。
            return null;
        }
        var def = SKTypeface.FromFamilyName(null);
        // 默认字体缺字形（常见于中文落进西文默认字体导致渲染成 □□）→ 按首个缺字字符向系统字体表匹配有字形的字体。
        foreach (var rune in content.EnumerateRunes())
        {
            if (System.Text.Rune.IsWhiteSpace(rune)) continue;
            if (def.ContainsGlyph(rune.Value)) continue;
            var cjk = SKFontManager.Default.MatchCharacter(rune.Value);
            if (cjk != null)
            {
                def.Dispose();
                return cjk;
            }
            break;
        }
        return def;
    }

    static SKColor ParseColor(string? css, string label)
    {
        if (string.IsNullOrWhiteSpace(css))
            throw Bad($"{label}缺失（#RRGGBB / #RRGGBBAA）");
        // 颜色一律按网页（CSS）写法：#RRGGBB 或 #RRGGBBAA（透明度在后）。
        // 不能直接交给 SKColor.Parse：它把 8 位读成 #AARRGGBB（透明度在前），
        // 前端/agent 传来的半透明色会被读成另一种颜色。
        var hex = css.Trim().TrimStart('#');
        if ((hex.Length != 6 && hex.Length != 8)
            || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var v))
            throw Bad($"{label}无法解析: '{css}'（#RRGGBB / #RRGGBBAA）");
        return hex.Length == 6
            ? new SKColor((byte)(v >> 16), (byte)(v >> 8), (byte)v, 0xFF)
            : new SKColor((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    static InvalidOperationException Bad(string message) => new(message);
}
