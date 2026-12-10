using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// 切片重拼重绘（线路三）：把已定 bbox 的元素裁下来、按背包方式排进一张联络表，
/// 配 JSON 提示词交给图模型一次调用重绘多个控件，返回图上再按每件的区域切回成图层。
///
/// ## 算法（顶层，先读这里）
///
/// ```
/// ① 定供应商 → 读它的 SizeBudget（minEdge/maxEdge/minArea/maxArea/multiple）
/// ② 目标尺寸 = 整数等比例缩放（小图 ×N、超模型上限收敛）
/// ③ 对齐 = 把【裁切框】外扩到 multiple 的倍数（吃周围真实像素；贴图边/超界就留透明空白）
/// ④ 装箱 = 槽位互不重叠；装不下就分批，绝不缩小内容
/// ⑤ 出表 = 表尺寸 = 内容边界向上对齐（扩的是空白边距），再钳进预算
/// ⑥ 切回 = 内容框按同一份整数变换反算回原图坐标
/// ```
///
/// ## 红线（这些不能越过）
///
/// 1. **禁止任何拉升**。内容的宽高必须由**同一个分母**算出（等比），绝不允许单独对宽或高做对齐取整。
///    `AlignUp(1066,32)=1088` 那种做法等于把图形横向拉伸 22px，是错的。
/// 2. **禁止浮点参与坐标计算**。缩放/反算一律用整数乘除（`a * b / c`），否则多次变换后误差累积、
///    落位与切回对不上。展示用的倍数可以算出来给人看，但不参与几何。
/// 3. **对齐只作用于「框」**：裁切框、槽位、表尺寸可以外扩对齐；内容比例本身不动。
///    bbox 通常不是 16/32 的倍数，所以对齐靠**扩大裁切框**（多裁一圈周围像素）实现——
///    有空间就吃真实像素，没空间（贴图边/超界）就留透明空白。
/// 4. **不裁掉内容**：bbox 超出原图要如实报错，不能裁完再当作完整结果。
/// 5. **尺寸来自供应商声明**，顺序是「先定模型 → 再排版」，不猜。
/// 6. **装不下就分批**，绝不为了让更多件挤进来而缩小元素。
/// 7. **小图按整数倍数放大**（缺省 ×4），不是拉到某个固定尺寸（那会占掉表的一大块、把别的元素压小）。
/// 8. **超大元素整幅模式**：裁切框 = 整张原图（同样按比例、不裁成方块），保持原位置。
///
/// ## 纯函数，零引擎/IO 依赖
/// </summary>
public static class SheetRedraw
{
    /// <summary>一批最多放几件元素（「5×5」的实际含义：模型一次能照看的区域数上限）。</summary>
    public const int MaxSlotsPerSheet = 25;

    /// <summary>
    /// 块与块之间的灰色间隔（px）。
    ///
    /// **这个值决定「模型画偏时会不会串格」**：模型重绘时的位置漂移实测 2~5px，
    /// 间隔小于漂移量，邻居的内容就会越过边界进入这一格，切回时被一起切走
    /// （2026-11-26 实测：隔 2px 时「星典图鉴」顶端压进了「占星唤取」那一格）。
    /// 8px 足以吸收漂移，又不像早期的 16px 那样白占面积。
    /// </summary>
    public const int DefaultGutter = 8;

    /// <summary>小图放大倍数（整数，用户定稿 2026-11-26：**×2**）。≤1 = 关闭。</summary>
    public const int UpscaleFactor = 2;

    /// <summary>「小图」判定阈值（长边）：低于它的才放大。</summary>
    public const int SmallItemLongEdge = 256;

    /// <summary>元素面积达到整屏的这个千分比 → 整幅模式（按整张原图比例进表，不裁成方块）。</summary>
    public const int WholeScreenAreaPerMille = 400;   // 40%

    static readonly SKColor GutterColor = new(206, 206, 206, 255);

    // ─────────────────────────── 尺寸预算（供应商能力） ───────────────────────────

    /// <summary>
    /// 模型的尺寸预算，**由 provider 适配器填**（从 providers.json 的 capabilities 解析）。
    ///
    /// 下限比上限更容易踩坑：模型拒收过小的图，而不少家的面积下限就在 1024 方图附近
    /// （fal 的 0.66Mpx ≈ 810 边长）。所以表尺寸必须同时钳在 [下限, 上限] 内。
    /// </summary>
    public sealed record SizeBudget(int MinEdge, int MaxEdge, long MinArea, long MaxArea, int Multiple)
    {
        /// <summary>什么都不声明时的保守缺省（1024 方图、16 对齐）。</summary>
        public static readonly SizeBudget Conservative = new(0, 1024, 1024L * 1024, 1024L * 1024, 16);

        /// <summary>
        /// **切片重绘的尺寸预算：2K 封顶**。
        ///
        /// 约束来自供应商的**真实校验规则**（MCP 源码 `domain/size.rs` 的 validate_size），
        /// 只是把上限压到 2K：
        /// - 边长 256 ~ **2048**（原规则允许更大，这条链按 2K 封顶）
        /// - 总像素 655,360 ~ **2048×2048**
        /// - 必须 **16** 的倍数
        /// - 长宽比 ≤ **3:1**
        ///
        /// 这些是**区间**，那 8 个「推荐尺寸」只是 README 建议、不是限制，所以不要写成固定表。
        /// </summary>
        public static readonly SizeBudget TwoK = new(
            MinEdge: 256, MaxEdge: 2048,
            MinArea: 655_360, MaxArea: 2048L * 2048,
            Multiple: 16)
        {
            // **只能落在标准价格档**（用户 2026-11-26 定稿）：
            // 自造 1088 这种「卡在两档之间」的尺寸会被按更高档计费，所以每条边只许取档位值。
            //
            // 注意档位下限：1024 是最小可用档——512² = 262k 低于厂商面积下限（655k），是非法尺寸。
            // 需要不同档位时由 provider 侧覆盖（见 Options.Budget）。
            PriceTiers = new[] { 1024, 1536, 2048 },
        };

    /// <summary>
    /// **计费档位的边长表**（升序）。非空时表尺寸只能取这些值——避免 1088 这种
    /// 「卡在两个价格档之间」的尺寸被按更高档收费。
    ///
    /// 取档规则：选**能装下内容的第一个（最小的）档**。
    /// </summary>
    public IReadOnlyList<int>? PriceTiers { get; init; }

        /// <summary>对齐倍数（保证 ≥1，避免除零）。</summary>
        public int Mult => Multiple > 0 ? Multiple : 16;

        /// <summary>长宽比上限（供应商校验规则：≤3:1）。</summary>
        public const double MaxAspectRatio = 3.0;

        /// <summary>最小合法边长：下限边长与下限面积取大者（对齐后）。0 = 无下限。</summary>
        public int MinLegalEdge
        {
            get
            {
                var byArea = MinArea > 0 ? (int)Math.Ceiling(Math.Sqrt(MinArea)) : 0;
                var edge = Math.Max(MinEdge, byArea);
                return edge <= 0 ? 0 : AlignUp(edge, Mult);
            }
        }

        /// <summary>把**画布尺寸**钳进预算（按倍数对齐）。这里扩的是画布，不动内容。</summary>
        public (int W, int H) Clamp(int w, int h)
        {
            w = Math.Max(Mult, AlignUp(w, Mult));
            h = Math.Max(Mult, AlignUp(h, Mult));

            // **价格档约束的是「长边」**：长边必须落在档位值上，不能卡在两档之间。
            //
            // 为什么（2026-11-26 修正）：厂商按长边分档计费，1056 / 1392 这种自造尺寸
            // 会被按**更高一档**计费——花 1536 的钱买 1056 的表。
            //
            // 做法：长边**向下**取到覆盖内容的最近档位（1024 → 1536 → 2048），
            // 短边保持内容需要（不抬，免得多出无用灰带）。
            // 例：内容 992×1036 → 1024 档装不下（1036>1024）→ 取 1536 档 → 1536×1040。
            //     内容 1936×1088 → 取 2048 档 → 2048×1088。
            if (PriceTiers is { Count: > 0 } tiers)
            {
                var sorted = tiers.OrderBy(x => x).ToList();
                var longEdge = Math.Max(w, h);
                var tier = sorted.FirstOrDefault(t => t >= longEdge, sorted[^1]);

                // 面积下限（扩短边，尽量保持比例）
                if (MinArea > 0 && (long)w * h < MinArea)
                {
                    var ratio = w / (double)Math.Max(1, h);
                    var needW = (int)Math.Ceiling(Math.Sqrt(MinArea * ratio));
                    var needH = (int)Math.Ceiling(needW / Math.Max(0.0001, ratio));
                    w = Math.Max(w, AlignUp(needW, Mult));
                    h = Math.Max(h, AlignUp(needH, Mult));
                }

                // 长边 = 档位值（只会向上取；如果内容本身超档，说明这一档装不下，
                // 由调用方看到 sheetH < contentH 后判装不下并升档）
                if (w >= h)
                {
                    w = tier;
                    h = AlignUp(Math.Max(h, MinArea > 0 ? (int)Math.Ceiling(MinArea / (double)tier) : 0), Mult);
                }
                else
                {
                    h = tier;
                    w = AlignUp(Math.Max(w, MinArea > 0 ? (int)Math.Ceiling(MinArea / (double)tier) : 0), Mult);
                }

                if (MaxEdge > 0 && tier > MaxEdge) tier = MaxEdge;
                return (w, h);
            }

            if (MaxEdge > 0 && (w > MaxEdge || h > MaxEdge))
            {
                var k = MaxEdge;
                var m = Math.Max(w, h);
                w = Math.Max(Mult, AlignDown(w * k / m, Mult));
                h = Math.Max(Mult, AlignDown(h * k / m, Mult));
            }
            if (MaxArea > 0 && (long)w * h > MaxArea)
            {
                // 面积开方是整数逼近：从 1 往下找最大的等比缩法
                var scale = 1000;
                while (scale > 1 && (long)(w * scale / 1000) * (h * scale / 1000) > MaxArea) scale--;
                w = Math.Max(Mult, AlignDown(w * scale / 1000, Mult));
                h = Math.Max(Mult, AlignDown(h * scale / 1000, Mult));
            }
            if (MinEdge > 0 && (w < MinEdge || h < MinEdge))
            {
                var k = MinEdge;
                var m = Math.Max(1, Math.Min(w, h));
                w = AlignUp(w * k / m, Mult);
                h = AlignUp(h * k / m, Mult);
            }
            // **画布面积下限**：厂商要求整张图不小于 MinArea。
            // 这只是「画布」的下限，跟内容该多大**无关**——内容按自己的需要画，空出来的部分就空着。
            // 所以这里只把画布扩到「刚好满足下限的、尽量接近内容形状的」尺寸，绝不按内容比例
            // 等比撑成畸形（那会让 628×992 变成 1312×1984，右下一大片空白）。
            if (MinArea > 0 && (long)w * h < MinArea)
            {
                // 保持内容长宽比的前提下，求满足面积要求的最小 w/h
                var ratio = w / (double)Math.Max(1, h);
                var need = Math.Ceiling(Math.Sqrt(MinArea * ratio));
                var needH = Math.Ceiling(need / Math.Max(0.0001, ratio));
                w = AlignUp((int)need, Mult);
                h = AlignUp((int)needH, Mult);
                // 取整后若仍不达标，再各抬一个对齐单位
                while ((long)w * h < MinArea) { w += Mult; h += Mult; }
            }
            // 下限放大后可能又破上限（畸形声明）：以能出的最大值为准
            if (MaxEdge > 0 && (w > MaxEdge || h > MaxEdge))
            {
                var k = MaxEdge;
                var m = Math.Max(w, h);
                w = Math.Max(Mult, AlignDown(w * k / m, Mult));
                h = Math.Max(Mult, AlignDown(h * k / m, Mult));
            }
            return (w, h);
        }

        /// <summary>预算是否自洽（下限不比上限大）。</summary>
        public bool IsConsistent => (MaxEdge <= 0 || MinLegalEdge <= MaxEdge) && (MaxArea <= 0 || MinArea <= MaxArea);

        /// <summary>派生一份「边长上限收窄到 <paramref name="maxEdge"/>」的预算（分批试小档用）。</summary>
        public SizeBudget WithMaxEdge(int maxEdge)
        {
            var e = MaxEdge > 0 ? Math.Min(MaxEdge, maxEdge) : maxEdge;
            var a = MaxArea;
            if (e > 0)
            {
                var cap = (long)e * e;
                a = a > 0 ? Math.Min(a, cap) : cap;
            }
            return this with { MaxEdge = e, MaxArea = a };
        }
    }

    /// <summary>重绘的可调参数。<paramref name="Budget"/> 由服务层从**已选定的模型**解析后传入。</summary>
    public sealed record Options(
        SizeBudget? Budget = null,
        int UpscaleFactor = UpscaleFactor,
        int SmallItemLongEdge = SmallItemLongEdge,
        int MaxSlotsPerSheet = MaxSlotsPerSheet)
    {
        public SizeBudget EffectiveBudget => Budget ?? SizeBudget.Conservative;
        public bool UpscaleSmallItems => UpscaleFactor > 1 && SmallItemLongEdge > 0;
        public int EffectiveMaxTargetEdge => MaxTargetEdgeOf(EffectiveBudget);
    }

    /// <summary>单件目标尺寸上限：模型最大边长，且不超过预算面积能容纳的方图边长。</summary>
    static int MaxTargetEdgeOf(SizeBudget budget)
    {
        var byArea = budget.MaxArea > 0 ? (int)Math.Sqrt(budget.MaxArea) : int.MaxValue;
        return Math.Min(budget.MaxEdge > 0 ? budget.MaxEdge : int.MaxValue, byArea);
    }

    // ─────────────────────────── 数据形状 ───────────────────────────

    /// <summary>要重绘的一件元素。Box 是原图坐标的 bbox。</summary>
    /// <summary>
    /// 要重绘的一件元素。
    /// <paramref name="Role"/> = 要取哪一部分（glyph/icon/plate/control/subject，见 <see cref="UiSplitRoles"/>）——
    /// 决定提示词里"保留什么、剔除什么"，也决定裁切框该紧还是该松。
    /// <paramref name="Group"/> = 拆分来源组（同一按钮拆出的几件共用，组内允许 bbox 重叠）。
    /// </summary>
    public sealed record Item(
        string ElementId, string Name, string Category, BboxMask.Box Box, string? Text,
        string Role = UiSplitRoles.Control, string Group = "");

    /// <summary>
    /// 一件元素在表里的落位。四个矩形各司其职，别混：
    ///
    /// - <paramref name="Source"/>：元素 bbox（原图坐标）。
    /// - <paramref name="Crop"/>：**实际裁切框**（原图坐标）= bbox 外扩到对齐倍数。可能超出原图边界
    ///   （超出的部分渲染时是透明）——**对齐就靠它吸收，内容比例一分不动**。
    /// - <paramref name="Slot"/>：表内槽位（含留白）= Draw 再向外扩 SlotPad。
    /// - <paramref name="Draw"/>：Crop 画进表里的矩形（尺寸已对齐）。
    ///
    /// 切回是**一步整数反算**：原图坐标 = Crop.Origin + (表内坐标 − Draw.Origin) × Crop / Draw。
    /// </summary>
    public sealed record Placement(
        int Index, string ElementId,
        BboxMask.Box Source, BboxMask.Box Crop,
        BboxMask.Box Slot, BboxMask.Box Draw)
    {
        /// <summary>整幅模式：这件是超大元素，裁切框 = 整张原图（同样按比例、不裁成方块）。</summary>
        public bool WholeFrame { get; init; }

        /// <summary>是否缩小了（内容被压）。判据纯整数比较：Draw 比 Crop 小。</summary>
        public bool IsDownscaled => Draw.W < Crop.W || Draw.H < Crop.H;

        /// <summary>放大的**整数**倍数（Draw 相对 Crop）；1 = 原尺寸。只用于展示。</summary>
        public int UpscaleTimes => Crop.W > 0 ? Math.Max(1, Draw.W / Crop.W) : 1;
    }

    /// <summary>一批的排版结果。表尺寸是**实际要申请的**（已按预算钳好）。</summary>
    public sealed record Layout(int SheetW, int SheetH, int Slots, IReadOnlyList<Placement> Placements)
    {
        /// <summary>这批用的预算。</summary>
        public SizeBudget Budget { get; init; } = SizeBudget.Conservative;
    }

    // ─────────────────────────── ① 目标尺寸（整数等比） ───────────────────────────

    /// <summary>
    /// 定每件元素的**内容**目标像素尺寸——**纯整数等比**。
    ///
    /// 关键：缩放时宽高用**同一个分母**（长边），所以 `W:H` 严格等于 `box.W:box.H`。
    /// 浮点四舍五入反而会破坏比例（1066×1088 各乘同一个浮点再各自取整，比例会漂）。
    ///
    /// 这里**不做任何对齐取整**——对齐交给裁切框（见 <see cref="MakeCrop"/>）。
    /// 返回的 W/H 通常不是 16/32 的倍数，这是正确的。
    /// </summary>
    internal static (int W, int H) TargetSize(BboxMask.Box box, int maxTargetEdge,
        int upscaleFactor, int smallItemLongEdge)
    {
        var longEdge = Math.Max(box.W, box.H);

        // 超模型上限：整数等比收敛（同一分母 longEdge）
        if (longEdge > maxTargetEdge)
            return (Math.Max(1, (int)((long)box.W * maxTargetEdge / longEdge)),
                    Math.Max(1, (int)((long)box.H * maxTargetEdge / longEdge)));

        // 小图：整数倍数放大
        if (upscaleFactor > 1 && smallItemLongEdge > 0 && longEdge < smallItemLongEdge)
            return (box.W * upscaleFactor, box.H * upscaleFactor);

        // 其余原尺寸
        return (box.W, box.H);
    }

    /// <summary>元素面积是否达到整屏的 <see cref="WholeScreenAreaPerMille"/>/1000（走整幅模式）。纯整数比较。</summary>
    public static bool IsWholeFrame(Item item, int sourceW, int sourceH)
        => sourceW > 0 && sourceH > 0
           && item.Box.W * (long)item.Box.H * 1000 >= (long)sourceW * sourceH * WholeScreenAreaPerMille;

    /// <summary>整屏级元素（只作提示，不拦截——它们走整幅模式照样能重绘）。</summary>
    public static IReadOnlyList<Item> WholeScreenItems(IReadOnlyList<Item> items, int sourceW, int sourceH)
        => items.Where(i => IsWholeFrame(i, sourceW, sourceH)).ToList();

    // ─────────────────────────── ② 裁切框（对齐在这里吸收） ───────────────────────────

    /// <summary>
    /// 由「元素 bbox + 目标尺寸 + 对齐倍数」算出裁切框与绘制矩形。**整个算法的关键一步**。
    ///
    /// 做法（全整数）：
    /// 1. 绘制尺寸 = 目标尺寸**向上对齐**到 multiple；
    /// 2. 裁切框 = 按 `box * draw / target` 反推（原图坐标，保持等比），并以 bbox 为中心外扩。
    ///
    /// 效果：
    /// - 画进表里的矩形尺寸是**对齐的**（模型友好）；
    /// - 内容在裁切框里的**相对比例与位置完全不变**（只多裁了一圈周围像素）；
    /// - 裁切框超出原图边界的部分，渲染时是透明（"没空间就扩出空的区域"）。
    ///
    /// 例：bbox 1066×1088、multiple 16、不缩放 → target 1066×1088、draw 1072×1088、
    /// crop 1072×1088（左右各多裁 3px 真实像素）。**绝不会把 1066 变成 1088 而高度不变（那是拉伸）。**
    /// </summary>
    internal static (BboxMask.Box Crop, BboxMask.Box Draw) MakeCrop(
        BboxMask.Box box, int targetW, int targetH, int multiple)
    {
        var mult = Math.Max(1, multiple);
        var drawW = AlignUp(Math.Max(1, targetW), mult);
        var drawH = AlignUp(Math.Max(1, targetH), mult);

        // 裁切框 = bbox 按 draw/target 反推（整数等比，与目标尺寸用同一分母）
        var cropW = Math.Max(1, (int)((long)box.W * drawW / Math.Max(1, targetW)));
        var cropH = Math.Max(1, (int)((long)box.H * drawH / Math.Max(1, targetH)));

        var cropX = box.X - (cropW - box.W) / 2;
        var cropY = box.Y - (cropH - box.H) / 2;
        return (new BboxMask.Box(cropX, cropY, cropW, cropH), new BboxMask.Box(0, 0, drawW, drawH));
    }

    // ─────────────────────────── ③ 单批排版 ───────────────────────────

    /// <summary>
    /// 把一批元素排进一张表（矩形装箱，shelf 分行）。
    ///
    /// 每件的绘制尺寸来自 <see cref="MakeCrop"/>（已对齐、比例未动）；槽位 = 绘制尺寸 + SlotPad。
    /// 排不下就返回 null，让调用方减件数或分批——**绝不为了多塞而缩小内容**。
    /// 表尺寸按内容边界向上对齐（扩的是空白边距），再钳进预算。
    /// </summary>
    public static Layout? TryPack(IReadOnlyList<Item> items, SizeBudget budget,
        int sourceW, int sourceH, Options? options = null, int gutter = DefaultGutter)
    {
        var opt = options ?? new Options(Budget: budget);
        if (items.Count == 0 || items.Count > opt.MaxSlotsPerSheet) return null;

        var mult = budget.Mult;
        var maxTarget = MaxTargetEdgeOf(budget);
        // 排版的可用区域按**正方形**算：边长取模型边长上限。
        // 目标是把内容铺满一个方形区域（见结尾的方形补齐），而不是排成扁长条。
        var inner = budget.MaxEdge > 0 ? budget.MaxEdge : 2048;

        // 算每件的裁切框与绘制尺寸
        var entries = items.Select(item =>
        {
            var whole = IsWholeFrame(item, sourceW, sourceH);
            if (whole)
            {
                // 整幅模式：内容就是整张原图；目标尺寸按模型上限收敛（整数等比）
                var (tw, th) = TargetSize(new BboxMask.Box(0, 0, sourceW, sourceH),
                    maxTarget, opt.UpscaleFactor, opt.SmallItemLongEdge);
                var (crop, draw) = MakeCrop(new BboxMask.Box(0, 0, sourceW, sourceH), tw, th, mult);
                return (Item: item, Whole: true, Crop: crop, Draw: draw);
            }
            var (itw, ith) = TargetSize(item.Box, maxTarget, opt.UpscaleFactor, opt.SmallItemLongEdge);
            var (icrop, idraw) = MakeCrop(item.Box, itw, ith, mult);
            return (Item: item, Whole: false, Crop: icrop, Draw: idraw);
        }).OrderByDescending(e => e.Draw.H).ThenByDescending(e => e.Draw.W).ToList();

        var placements = new List<Placement>(entries.Count);

        // **四周不留白**（2026-11-26 用户要求）：表的外边缘就是内容的边缘，
        // 不在最外圈再垫一圈灰。块与块之间的分界线完全由 gutter 提供
        // （切空位时 Inflate(gutter)：占用的矩形向外扩 gutter，后续件自然离它 gutter 远）。
        var only = entries.Count == 1;
        const int padX = 0;
        const int padY = 0;
        var widest = entries.Max(e => e.Draw.W);

        // **按价格档优先搜索排版宽度**。
        //
        // 价格档约束的是**长边**：排版时把「可用宽度」限制在当前档位内，
        // 保证排出来的长边不超过这一档 → 不会滑进更贵的档。
        // 顺序：先在 1024 档能装下就装；装不下升 1536；再装不下 2048。
        var tierEdges = budget.PriceTiers is { Count: > 0 } tiers
            ? tiers.OrderBy(x => x).ToList()
            : new List<int> { inner };

        (List<Placement> Items, int UsedW, int UsedH, double Score)? best = null;
        foreach (var tier in tierEdges)
        {
            if (tier < widest) continue;               // 这档连最宽的单件都放不下
            for (var w = widest; w <= tier; w += mult * 4)
            {
                var candidate = PackWithWidth(entries, w, tier, padX, padY, gutter, mult);
                if (candidate == null) continue;
                if (best == null || candidate.Value.Score < best.Value.Score) best = candidate;
            }
            // 这一档内找到能装下的排法就**停止升档**（不试更贵的大表）
            if (best != null) break;
        }
        if (best == null) return null;

        var (placements2, usedW, usedH, _) = best.Value;
        placements.AddRange(placements2);

        // 表尺寸 = **内容实际形状**（宽高各自向上对齐），不强制方形。
        //
        // 「方形优先」指的是**拼图排版时优先凑成方形**（上面按评分挑宽度就是在做这件事），
        // **不是把表硬撑成正方形**——那会在内容只有一行时浪费大半张表
        // （实测 51 个元素分批后，方形补齐让填充率掉到 45%）。
        //
        // 256 下限只防「表小到没有意义」（单件时 16），**不是留白**：
        // 内容本来就比它大时完全不起作用。
        var contentW = Math.Max(only ? 16 : 256, usedW);
        var contentH = Math.Max(only ? 16 : 256, usedH);
        var wantW = AlignUp(contentW, mult);
        var wantH = AlignUp(contentH, mult);
        var (sheetW, sheetH) = budget.Clamp(wantW, wantH);
        // 钳小了装不下 → 这批装不下（要么减件，要么换更大的模型）
        if (sheetW < contentW || sheetH < contentH) return null;

        return new Layout(sheetW, sheetH, placements.Count, placements) { Budget = budget };
    }

    /// <summary>
    /// 按给定宽度做一次 shelf 分行，返回落位、实际占用宽高，以及**方形贴近度评分**。
    /// 评分 = 长宽比偏离 1 的程度 × 面积占用（越小越好）。排不下返回 null。
    /// </summary>
    static (List<Placement> Items, int UsedW, int UsedH, double Score)? PackWithWidth(
        IReadOnlyList<(Item Item, bool Whole, BboxMask.Box Crop, BboxMask.Box Draw)> entries,
        int packWidth, int maxHeight, int padX, int padY, int gutter, int mult)
    {
        // **MaxRects 装箱**（不是 shelf 分行）。
        //
        // shelf 的毛病：只会"往右排、排满一行换行"，一行的行高由最高的那件决定——
        // 矮件旁边就空着（实测「占星唤取」右边一大块空白，能放下好几个小图标）。
        // MaxRects 维护一组空矩形，每件找**浪费空间最小**的空位塞，塞完把空位切开——
        // 小块能填进大块旁边的缝里，利用率通常 85-95%。
        var free = new List<BboxMask.Box>
        {
            // 可用区 = 内边距之内那整块：**尺寸就是 packWidth × maxHeight，起点让出 pad**。
            // 之前写成 new(padX, padY, packWidth, maxHeight)，右下角跑到 padX+packWidth，
            // 外面算表尺寸时又加一次 pad → pad 被算两遍，1024 档实测排出 992×1056（长边超档）。
            new(padX, padY, Math.Max(1, packWidth - padX * 2), Math.Max(1, maxHeight - padY * 2)),
        };

        var list = new List<Placement>(entries.Count);
        var index = 0;
        var usedW = padX;
        var usedH = padY;

        foreach (var e in entries)
        {
            // **槽位 = 内容尺寸**（不再往外垫 slotPad）：内容铺满自己的格子，
            // 块间间隔完全由 gutter 提供（切空位时 Inflate(gutter)）。
            var pw = e.Draw.W;
            var ph = e.Draw.H;

            // 找「放得下且浪费最小」的空位（浪费 = 空位面积 - 本件面积；同浪费取更靠上的）
            var bestIdx = -1;
            long bestWaste = long.MaxValue;
            for (var i = 0; i < free.Count; i++)
            {
                var r = free[i];
                if (r.W < pw || r.H < ph) continue;
                var waste = (long)r.W * r.H - (long)pw * ph;
                if (waste < bestWaste || (waste == bestWaste && (bestIdx < 0 || r.Y < free[bestIdx].Y)))
                {
                    bestWaste = waste;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0) return null;   // 放不下

            var slot = new BboxMask.Box(free[bestIdx].X, free[bestIdx].Y, pw, ph);
            // **内容就画在槽位原点**（不内缩）：最外圈那件必须贴到表边，
            // 否则表四周露出一圈灰（2026-11-26 用户要求）。
            // 块与块之间的间隔由下面 `Inflate(gutter)` 在切空位时保证，不靠内容内缩。
            var drawInTable = new BboxMask.Box(slot.X, slot.Y, e.Draw.W, e.Draw.H);
            list.Add(new Placement(index++, e.Item.ElementId, e.Item.Box, e.Crop, slot, drawInTable)
            {
                WholeFrame = e.Whole,
            });

            // **切空位**：MaxRects 要求把所有与「刚占用的矩形（含 gutter）」相交的空位都切开，
            // 不只是选中的那一个——否则别的空位仍覆盖这片区域，后面的元素会被放进重叠位置。
            // （这就是之前图上出现两块压在一起的原因。）
            var occupied = slot.Inflate(gutter);
            var next = new List<BboxMask.Box>(free.Count + 4);
            foreach (var r in free)
            {
                if (!r.Intersects(occupied)) { next.Add(r); continue; }
                // 上
                if (occupied.Y > r.Y)
                    next.Add(new BboxMask.Box(r.X, r.Y, r.W, occupied.Y - r.Y));
                // 下
                if (occupied.Bottom < r.Bottom)
                    next.Add(new BboxMask.Box(r.X, occupied.Bottom, r.W, r.Bottom - occupied.Bottom));
                // 左
                if (occupied.X > r.X)
                    next.Add(new BboxMask.Box(r.X, r.Y, occupied.X - r.X, r.H));
                // 右
                if (occupied.Right < r.Right)
                    next.Add(new BboxMask.Box(occupied.Right, r.Y, r.Right - occupied.Right, r.H));
            }
            free = next.Where(b => b.W > 0 && b.H > 0).ToList();
            PruneContained(free);

            usedW = Math.Max(usedW, slot.Right + padX);
            usedH = Math.Max(usedH, slot.Bottom + padY);
        }

        // 评分：长宽比越接近 1 越好；同分时占用面积小的优先
        var ratio = Math.Max(usedW, usedH) / (double)Math.Max(1, Math.Min(usedW, usedH));
        var score = ratio * (usedW * usedH);
        return (list, usedW, usedH, score);
    }

    /// <summary>去掉被其它空矩形完全包含的空位（MaxRects 标准剪枝，避免空位列表无限膨胀）。</summary>
    static void PruneContained(List<BboxMask.Box> free)
    {
        for (var i = free.Count - 1; i >= 0; i--)
        {
            for (var j = 0; j < free.Count; j++)
            {
                if (i == j) continue;
                var a = free[i];
                var b = free[j];
                if (a.X >= b.X && a.Y >= b.Y && a.Right <= b.Right && a.Bottom <= b.Bottom)
                {
                    free.RemoveAt(i);
                    break;
                }
            }
        }
    }

    // ─────────────────────────── ④ 智能分批 ───────────────────────────

    /// <summary>一批：序号、排版、参与的原始元素、尺寸报告。</summary>
    public sealed record BatchPlan(int Index, Layout Layout, IReadOnlyList<Item> Items, SizeReport Size)
    {
        public string Summary => $"第 {Index} 批：{Size.Summary}";
    }

    /// <summary>
    /// **智能分批**（背包 + 首次适应递减）：
    /// 1. 整屏级元素各自独占一批（它们要整幅重绘）；
    /// 2. 其余按面积降序，逐个试着塞进当前批；塞不下留给下一批；
    /// 3. 一批定稿 → 开下一批。批数 = 模型调用次数。
    ///
    /// <paramref name="budget"/> 必须来自**已选定的模型**（先定供应商，再排版）。
    /// </summary>
    public static IReadOnlyList<BatchPlan> PlanBatches(
        IReadOnlyList<Item> items, SizeBudget budget, int sourceW, int sourceH,
        Options? options = null, int gutter = DefaultGutter)
    {
        if (items == null || items.Count == 0)
            throw new InvalidOperationException("切片重绘至少需要一个元素");
        foreach (var it in items)
            if (it.Box.W <= 0 || it.Box.H <= 0)
                throw new InvalidOperationException($"元素 {it.ElementId}（{it.Name}）的 bbox 尺寸非正: {it.Box.W}×{it.Box.H}");
        if (!budget.IsConsistent)
            throw new InvalidOperationException(
                $"模型尺寸预算自相矛盾（最小合法边长 {budget.MinLegalEdge} > 最大边长 {budget.MaxEdge}）：检查 providers.json 的声明");

        var opt = options ?? new Options(Budget: budget);
        var plans = new List<BatchPlan>();
        var index = 0;

        // ① 整屏级：各自独占一批
        foreach (var wholeItem in items.Where(i => IsWholeFrame(i, sourceW, sourceH))
                     .OrderByDescending(i => i.Box.W * (long)i.Box.H))
        {
            var layout = TryPack(new[] { wholeItem }, budget, sourceW, sourceH, opt, gutter)
                ?? throw new InvalidOperationException(
                    $"整屏级元素 {wholeItem.ElementId}（{wholeItem.Name}）连独占一张表都排不下：" +
                    $"模型上限 {budget.MaxEdge}px / {budget.MaxArea / 1_000_000.0:F1}Mpx，原图 {sourceW}×{sourceH}");
            plans.Add(new BatchPlan(++index, layout, new[] { wholeItem }, Describe(layout, new[] { wholeItem })));
        }

        // ② 其余：**只有 keep 指令不冲突的 role 才能进同一批**。
        //
        // 按 role 分批的唯一理由是**指令互斥**：同一张图里同时要「剔除文字、只留底板」（plate）
        // 和「只留字形、剔除底板」（glyph），模型只能二选一、两边都画坏。
        //
        // 但互斥是**成对的具体关系**，不是「凡不同 role 就得分开」。判据收在
        // UiSplitRoles.CanShareBatch 一处（§18 唯一入口，这里不许另写 role 比较）：
        //   body 族（subject/plate/control）—— 同取整块本体，指令同向，可合表；
        //   detail 族（icon/glyph）—— 同取紧裁的小块，指令同向，可合表；
        //   跨族只放行 subject × detail（用户 2026-11-26 要求：头像与文字合批，省一次调用）；
        //   plate/control × detail 仍禁止（正面冲突）。
        var rest = items.Where(i => !IsWholeFrame(i, sourceW, sourceH))
            .OrderBy(i => RoleOrder(i.Role))
            .ThenByDescending(i => i.Box.W * (long)i.Box.H)
            .ToList();

        // 聚簇：逐件塞进第一个「所有成员都相容」的簇。
        // 顺序敏感是有意的：RoleOrder 让 body 族靠前，后面来的 detail 件遇到 subject 簇能并进去、
        // 遇到 plate/control 簇则另开一簇（因为 CanShareBatch 拒绝那一组）。
        var clusters = new List<List<Item>>();
        foreach (var item in rest)
        {
            var hit = clusters.FirstOrDefault(c =>
                c.All(other => UiSplitRoles.CanShareBatch(other.Role, item.Role)));
            if (hit != null) hit.Add(item);
            else clusters.Add(new List<Item> { item });
        }

        foreach (var cluster in clusters)
        {
            var queue = cluster.ToList();
            // **先试最小价格档**：只要能塞进小档就绝不升档。
            // 一升档就「把剩下的全吃进来」会让一张 2048 表装 23 件——
            // 拆成两张 1024 表更省（每档价格不同），也让模型每张表负担更轻。
            var tierEdges = budget.PriceTiers is { Count: > 0 } tiers
                ? tiers.OrderBy(x => x).ToList()
                : new List<int> { budget.MaxEdge > 0 ? budget.MaxEdge : 2048 };

            while (queue.Count > 0)
            {
                // **整组优先一张表**（用户 2026-11-26 定稿）：先在最小档试装**整组**，
                // 装不下就升档（1024 → 1536 → 2048），只有到 2048 还装不下才拆批。
                // 不这么做的话，23 个按钮会平白拆成 11+12 两张表——多花一次调用。
                (List<Item> Batch, int TierEdge)? chosen = null;
                foreach (var tier in tierEdges)
                {
                    var tierBudget = budget.WithMaxEdge(tier);
                    if (TryPack(queue, tierBudget, sourceW, sourceH, opt, gutter) != null)
                    {
                        chosen = (new List<Item>(queue), tier);   // 整组装得下 → 就它
                        break;
                    }
                }

                if (chosen != null)
                {
                    var (whole, tierWhole) = chosen.Value;
                    var layoutWhole = TryPack(whole, budget.WithMaxEdge(tierWhole), sourceW, sourceH, opt, gutter)!;
                    plans.Add(new BatchPlan(++index, layoutWhole, whole, Describe(layoutWhole, whole)));
                    queue.Clear();
                    break;
                }

                // 2048 也装不下整组 → 只能拆：取「最小档能装下的最大子集」逐批产出
                (List<Item> Batch, int TierEdge)? split = null;
                foreach (var tier in tierEdges)
                {
                    var tierBudget = budget.WithMaxEdge(tier);
                    var batchT = new List<Item>();
                    foreach (var item in queue)
                    {
                        var trial = new List<Item>(batchT) { item };
                        if (TryPack(trial, tierBudget, sourceW, sourceH, opt, gutter) != null) batchT.Add(item);
                    }
                    if (batchT.Count == 0) continue;
                    split = (batchT, tier);
                    break;
                }
                if (split == null)
                {
                    var first = queue[0];
                    throw new InvalidOperationException(
                        $"元素 {first.ElementId}（{first.Name}）{first.Box.W}×{first.Box.H}（role={first.Role}）" +
                        $"在最大档（{tierEdges.Max()}px）也放不下。换更大的模型，或先缩小它");
                }
                var (batch, tierEdge) = split.Value;
                var layout = TryPack(batch, budget.WithMaxEdge(tierEdge), sourceW, sourceH, opt, gutter)
                             ?? throw new InvalidOperationException($"批次排版失败（内部不一致）: {batch.Count} 件");
                plans.Add(new BatchPlan(++index, layout, batch, Describe(layout, batch)));
                queue = queue.Where(i => !batch.Contains(i)).ToList();
            }
        }

        return plans;
    }

    /// <summary>
    /// role 的排列顺序（决定批次先后）：先做「结构」（底板），再做「内容」（图标/文字）。
    /// 顺序本身不影响正确性（各批独立），只是让产出顺序符合人看图先看结构再抠细节的习惯。
    /// 顺序**还决定谁能进谁的簇**（聚簇是首次适应）：头像（Subject=0）先开簇，
    /// 后面来的元素只有跟簇内全部相容才进得去。所以头像要配对的 glyph 必须排在 icon 之前——
    /// 否则 icon 先占了头像簇，glyph 撞上「glyph×icon 冲突」被挤走，
    /// 「头像+文字」这个目标就丢了（2026-11-26 实测踩到）。
    /// </summary>
    static int RoleOrder(string role) => role switch
    {
        UiSplitRoles.Subject => 0,
        UiSplitRoles.Glyph => 1,      // 文字紧跟在头像后面：它才是要跟头像配对的那一类
        UiSplitRoles.Plate => 2,
        UiSplitRoles.Control => 3,
        UiSplitRoles.Icon => 4,
        _ => 5,
    };

    /// <summary>分批评测（提交前看「要几次调用、每批装什么」）。</summary>
    public static string DescribeBatches(IReadOnlyList<BatchPlan> plans)
    {
        if (plans.Count == 0) return "没有需要重绘的元素";
        var total = plans.Sum(p => p.Items.Count);
        var text = $"{total} 个元素分 {plans.Count} 批（= {plans.Count} 次模型调用）："
                   + string.Join("；", plans.Select(p => p.Summary));
        var warns = plans.SelectMany(p => p.Size.Warnings).ToList();
        return warns.Count > 0 ? text + "\n注意：" + string.Join("；", warns) : text;
    }

    // ─────────────────────────── ⑤ 尺寸报告 ───────────────────────────

    /// <summary>尺寸预算报告：每件分到多少像素、谁被放大、谁被压、谁是整幅模式。</summary>
    public sealed record SizeReport(string Summary, IReadOnlyList<string> Warnings, IReadOnlyList<string> Upscaled);

    public static SizeReport Describe(Layout layout, IReadOnlyList<Item>? items = null)
    {
        var nameOf = items?.ToDictionary(i => i.ElementId, i => i.Name, StringComparer.Ordinal)
                     ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var warnings = new List<string>();
        var upscaled = new List<string>();

        foreach (var p in layout.Placements)
        {
            var label = nameOf.TryGetValue(p.ElementId, out var n) ? $"{p.ElementId}（{n}）" : p.ElementId;
            if (p.WholeFrame)
                upscaled.Add($"{label}整幅模式（原图 {p.Crop.W}×{p.Crop.H} 按原比例进表）");
            else if (p.IsDownscaled)
                warnings.Add($"{label}{p.Source.W}×{p.Source.H} 只能放 {p.Draw.W}×{p.Draw.H}" +
                             $"（被压 {p.Crop.W / Math.Max(1, p.Draw.W)} 倍以内）：表不够大，分批或换更大的模型");
            else if (p.UpscaleTimes > 1)
                upscaled.Add($"{label}{p.Source.W}×{p.Source.H} → {p.Draw.W}×{p.Draw.H}（放大 {p.UpscaleTimes}×）");
        }

        var whole = layout.Placements.Count(p => p.WholeFrame);
        var wholeText = whole > 0 ? $"；其中 {whole} 件整幅模式" : "";
        var upText = upscaled.Count > 0 ? $"；放大的 {upscaled.Count} 件" : "";
        var summary = $"{layout.Slots} 件排进 {layout.SheetW}×{layout.SheetH} 的表{wholeText}{upText}";
        return new SizeReport(summary, warnings, upscaled);
    }

    // ─────────────────────────── ⑥ 出联络表 ───────────────────────────

    /// <summary>
    /// 按排版把原图内容画进表里。
    ///
    /// 每件画的是它的**裁切框**那块（可能含超出原图的区域 → 那里透明），按 Draw 的尺寸落位。
    /// 因此内容比例与相对位置都保持不变——对齐只体现在裁切框/绘制框上。
    /// 整幅模式同理（裁切框 = 整张原图 + 对齐扩边）。
    ///
    /// 不画编号也不画格线（画了模型会照着复制），编号在 JSON 里说清。
    /// </summary>
    public static byte[] RenderSheet(byte[] sourcePng, Layout layout)
    {
        if (layout == null) throw new ArgumentNullException(nameof(layout));
        using var src = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidOperationException("联络表源图无法解码，仅支持有效的 PNG/JPEG/WebP");

        using var bmp = new SKBitmap(new SKImageInfo(layout.SheetW, layout.SheetH, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(GutterColor);
            using var clear = new SKPaint { BlendMode = SKBlendMode.Clear };
            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

            foreach (var p in layout.Placements)
            {
                // 槽位保持灰底（不透明）——**间隔必须对模型可见**，否则它分不清相邻两块。
                // 只把「内容区」清成透明：这样控件外都是纯透明，而块与块之间的留白仍是浅灰，
                // 正好落实提示词里「浅灰间隔只是排版辅助，不要出现在任何区域里」。
                canvas.DrawRect(new SKRect(p.Draw.X, p.Draw.Y, p.Draw.Right, p.Draw.Bottom), clear);

                // 元素完全落在原图之外 → 如实报错（不静默画空白）
                var visible = p.Crop.ClampTo(src.Width, src.Height);
                if (visible == null)
                    throw new InvalidOperationException(
                        $"元素 {p.ElementId} 的 bbox 完全在原图之外: ({p.Source.X},{p.Source.Y}) {p.Source.W}×{p.Source.H}");

                // 把「裁切框 ∩ 原图」那块画到对应的 Draw 子区域上（整数换算）。
                // 超出原图的部分保持透明（"没空间就扩出空的区域"）。
                var v = visible.Value;
                var dstX = p.Draw.X + (v.X - p.Crop.X) * p.Draw.W / Math.Max(1, p.Crop.W);
                var dstY = p.Draw.Y + (v.Y - p.Crop.Y) * p.Draw.H / Math.Max(1, p.Crop.H);
                var dstW = Math.Max(1, v.W * p.Draw.W / Math.Max(1, p.Crop.W));
                var dstH = Math.Max(1, v.H * p.Draw.H / Math.Max(1, p.Crop.H));

                canvas.DrawBitmap(src,
                    new SKRect(v.X, v.Y, v.Right, v.Bottom),
                    new SKRect(dstX, dstY, dstX + dstW, dstY + dstH),
                    sampling);
            }
        }
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("联络表编码失败");
        return data.ToArray();
    }

    // ─────────────────────────── ⑦ 切回 ───────────────────────────

    /// <summary>一件的切回结果。<paramref name="Bounds"/> 是**原图像素**坐标（可直接当图层落位）。</summary>
    public sealed record CellResult(int Index, string ElementId, BboxMask.Box Bounds, byte[] Png);

    public sealed record SplitResult(
        IReadOnlyList<CellResult> Cells,
        IReadOnlyList<string> EmptyElementIds,
        int ReturnedW, int ReturnedH,
        int SheetW, int SheetH,
        bool LikelyLayoutMismatch);

    /// <summary>
    /// 返回图按每件的槽位切回：槽位内取 alpha 非透明外接框，**整数一步反算**回原图坐标：
    /// `原图 = Crop.Origin + (表内 − Draw.Origin) × Crop / Draw`。
    ///
    /// 全程整数：没有浮点累积误差。返回图尺寸与表不一致时按比例先折回表坐标。
    /// 空格（alpha 全透明）不猜、不兜底，收进 EmptyElementIds 由调用方如实报。
    /// </summary>
    public static SplitResult SplitReturned(byte[] returnedPng, Layout layout, int alphaThreshold = 8)
    {
        if (layout == null) throw new ArgumentNullException(nameof(layout));
        using var sheet = SKBitmap.Decode(returnedPng)
            ?? throw new InvalidOperationException("重绘返回图无法解码，仅支持有效的 PNG/JPEG/WebP");
        if (sheet.Width <= 0 || sheet.Height <= 0)
            throw new InvalidOperationException("重绘返回图尺寸为 0");

        var cells = new List<CellResult>(layout.Placements.Count);
        var empty = new List<string>();
        foreach (var p in layout.Placements)
        {
            // 返回图坐标 → 表坐标（整数）
            var sx = (int)((long)p.Slot.X * sheet.Width / Math.Max(1, layout.SheetW));
            var sy = (int)((long)p.Slot.Y * sheet.Height / Math.Max(1, layout.SheetH));
            var sw = Math.Max(1, (int)((long)p.Slot.W * sheet.Width / Math.Max(1, layout.SheetW)));
            var sh = Math.Max(1, (int)((long)p.Slot.H * sheet.Height / Math.Max(1, layout.SheetH)));
            var slotBox = new BboxMask.Box(sx, sy, sw, sh).ClampTo(sheet.Width, sheet.Height);
            if (slotBox is not { } sb) { empty.Add(p.ElementId); continue; }

            using var slotBitmap = Crop(sheet, sb);
            var content = AlphaBoundsOf(slotBitmap, alphaThreshold);
            if (content is null) { empty.Add(p.ElementId); continue; }

            // 内容在返回图上的绝对坐标 → 折回表坐标
            var absX = sb.X + content.Value.X;
            var absY = sb.Y + content.Value.Y;
            var tableX = (int)((long)absX * layout.SheetW / sheet.Width);
            var tableY = (int)((long)absY * layout.SheetH / sheet.Height);
            var tableW = Math.Max(1, (int)((long)content.Value.W * layout.SheetW / sheet.Width));
            var tableH = Math.Max(1, (int)((long)content.Value.H * layout.SheetH / sheet.Height));

            // 表坐标 → 原图坐标（整数一步反算，Crop 本身就是原图坐标）
            var origX = p.Crop.X + (tableX - p.Draw.X) * p.Crop.W / Math.Max(1, p.Draw.W);
            var origY = p.Crop.Y + (tableY - p.Draw.Y) * p.Crop.H / Math.Max(1, p.Draw.H);
            var origW = Math.Max(1, tableW * p.Crop.W / Math.Max(1, p.Draw.W));
            var origH = Math.Max(1, tableH * p.Crop.H / Math.Max(1, p.Draw.H));

            var bounds = new BboxMask.Box(origX, origY, origW, origH);

            using var tight = Crop(slotBitmap, content.Value);
            cells.Add(new CellResult(p.Index, p.ElementId, bounds, Encode(tight)));
        }

        var likelyMismatch = empty.Count > 0 && cells.Count > 0 && empty.Count > cells.Count;
        return new SplitResult(cells, empty, sheet.Width, sheet.Height,
            layout.SheetW, layout.SheetH, likelyMismatch);
    }

    static BboxMask.Box? AlphaBoundsOf(SKBitmap bmp, int alphaThreshold)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                if (bmp.GetPixel(x, y).Alpha <= alphaThreshold) continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
        return maxX < 0 ? null : new BboxMask.Box(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    static SKBitmap Crop(SKBitmap source, BboxMask.Box box)
    {
        var dst = new SKBitmap(new SKImageInfo(box.W, box.H, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(source,
            new SKRect(box.X, box.Y, box.Right, box.Bottom),
            new SKRect(0, 0, box.W, box.H),
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.Nearest));
        return dst;
    }

    static byte[] Encode(SKBitmap bmp)
    {
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("切片编码失败");
        return data.ToArray();
    }

    // ─────────────────────────── ⑧ JSON 提示词 ───────────────────────────

    /// <summary>
    /// 生成 JSON 提示词。
    ///
    /// **task 与 rules 从本批实际内容派生**（2026-11-26 定稿）：写死的全局规则对每一批都是
    /// 同一句空话，模型从里面学不到任何关于「这批有什么」的信息。
    /// 所以这里先按本批 items 的真实 role 组成，说出这批是什么、要做什么；
    /// 逐件的意图仍由 controls[].keep 一句话给出，全局不重复。
    ///
    /// 区域大小各不相同（不是等分网格），所以逐件给绝对坐标而不是"第 N 格"。
    /// </summary>
    public static string BuildPromptJson(Layout layout, IReadOnlyList<Item> items, string? extraRule = null)
    {
        if (layout == null) throw new ArgumentNullException(nameof(layout));
        var byId = items.ToDictionary(i => i.ElementId, StringComparer.Ordinal);

        // 本批的真实构成：按 role 数一遍，据此写 task 与 rules。
        var roleCounts = layout.Placements
            .Select(p => byId.TryGetValue(p.ElementId, out var it) ? it.Role : UiSplitRoles.Control)
            .GroupBy(r => r, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ToList();

        var task = DescribeTask(roleCounts);
        var rules = RulesForRoles(roleCounts.Select(g => g.Key).ToList());
        if (!string.IsNullOrWhiteSpace(extraRule)) rules.Add(extraRule.Trim());

        // **模型只需要「处理哪块 + 要什么」**（用户 2026-11-26 定稿）。
        // 不给 id / category / 原图尺寸 / 两套冗余坐标——原坐标是切回时用的，模型用不上。
        var controls = new List<object>(layout.Placements.Count);
        foreach (var p in layout.Placements)
        {
            var item = byId.TryGetValue(p.ElementId, out var found) ? found : null;
            var role = item?.Role ?? UiSplitRoles.Control;
            var entry = new Dictionary<string, object?>
            {
                // 区域坐标（模型唯一需要的位置信息）
                ["area"] = new { x = p.Draw.X, y = p.Draw.Y, w = p.Draw.W, h = p.Draw.H },
                ["keep"] = UiSplitRoles.KeepInstruction(role),
            };
            // **放大过的图必须说明这一点**（用户定稿）：否则模型会把放大后的糊边当成原样照抄。
            if (!p.WholeFrame && p.UpscaleTimes > 1)
                entry["sharpen"] = $"这块是放大 {p.UpscaleTimes} 倍后的图，画清晰些。";
            // 整幅模式：这块是原图的一部分，按原比例还原
            if (p.WholeFrame)
                entry["note"] = "这块是原图的一部分，按原比例还原，位置与形状跟着原图。";
            // 图片字必须逐字原文（模型照抄，不许改写）
            if (item is { Text: { Length: > 0 } text }) entry["text"] = text;
            controls.Add(entry);
        }

        var doc = new Dictionary<string, object?>
        {
            ["task"] = task,
            ["output"] = new Dictionary<string, object?>
            {
                ["background"] = "transparent",
                ["format"] = "png",
                ["size"] = new[] { layout.SheetW, layout.SheetH },
            },
            ["rules"] = rules,
            ["controls"] = controls,
        };

        return JsonSerializer.Serialize(doc, PromptJsonOptions);
    }

    /// <summary>
    /// 本批要做什么 —— **按实际 role 组成写**，不写通用空话。
    ///
    /// 例：16 件里 1 头像 + 15 文字 → 「把图里 15 处文字和 1 个主体分别抠出来，各自独立、背景透明。」
    /// 这样说模型知道这批里有文字也有头像，不会拿一种意图套整张表。
    /// </summary>
    static string DescribeTask(IReadOnlyList<IGrouping<string, string>> roleCounts)
    {
        var parts = roleCounts.Select(g => $"{g.Count()} {RoleChipName(g.Key)}").ToList();
        var what = string.Join("、", parts);
        return $"把图里这 {what} 分别抠出来，各自独立、背景透明。";
    }

    /// <summary>role 在提示词里的称呼（不用「控件」这种模糊词）。</summary>
    static string RoleChipName(string role) => role switch
    {
        UiSplitRoles.Glyph => "处文字",
        UiSplitRoles.Icon => "个图标",
        UiSplitRoles.Plate => "块底板",
        UiSplitRoles.Subject => "个主体",
        UiSplitRoles.Background => "块背景",
        _ => "块整体",
    };

    /// <summary>
    /// 本批的全局规则 —— **由本批实际出现的 role 决定**：
    /// 只有文字时才提「文字」；隔行混装才提「各画各的、不要串」。
    /// 通用的「不要改风格 / 不要移动」始终保留（它们对任何内容都成立且必要）。
    /// </summary>
    static List<string> RulesForRoles(IReadOnlyList<string> roles)
    {
        var rules = new List<string>
        {
            "每个区域只输出该区域里的那件东西，其余部分透明。",
            "它的位置和大小跟输入图一样，不要移动、不要缩放。",
            "不要重新设计、不要改风格、不要改颜色，照原样精修。",
        };

        var hasGlyph = roles.Contains(UiSplitRoles.Glyph);
        var hasIcon = roles.Contains(UiSplitRoles.Icon);
        var hasSubject = roles.Contains(UiSplitRoles.Subject);
        var hasPlate = roles.Contains(UiSplitRoles.Plate);

        // 文字批最容易出的事：把字后面的装饰底（斜线光纹、星芒、底框）一起留下。
        // 只要本批有文字就加这条——不看是否混装：实测混批里正是这 15 个字被留了底。
        if (hasGlyph)
            rules.Add("文字后面的底色、纹理、光效都不要。");

        // 图标同理（底座光晕、圆形底盘）。
        if (hasIcon)
            rules.Add("图标后面的底色、底盘、光晕都不要。");

        // 混装批：必须明确说各画各的，否则模型会把整批当一种东西处理。
        if (roles.Count > 1)
            rules.Add("每个区域各画各的，不要把别的区域的内容画进来。");

        return rules;
    }

    static readonly JsonSerializerOptions PromptJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ─────────────────────────── 工具 ───────────────────────────

    /// <summary>向上对齐到 multiple 的倍数（v≤0 时返回一个 multiple）。</summary>
    static int AlignUp(int v, int multiple) => v <= 0 ? multiple : (v + multiple - 1) / multiple * multiple;

    /// <summary>向下对齐到 multiple 的倍数（至少一个 multiple）。</summary>
    static int AlignDown(int v, int multiple) => v <= 0 ? multiple : Math.Max(multiple, v / multiple * multiple);

    /// <summary>测试用：给定元素，返回目标尺寸（整数等比，未对齐）。</summary>
    internal static (BboxMask.Box Box, int W, int H) TargetSizeForTest(Item item, int maxTargetEdge,
        int upscaleFactor = UpscaleFactor, int smallItemLongEdge = SmallItemLongEdge)
    {
        var (w, h) = TargetSize(item.Box, maxTargetEdge, upscaleFactor, smallItemLongEdge);
        return (item.Box, w, h);
    }

    /// <summary>测试用：直接跑分批。</summary>
    internal static IReadOnlyList<BatchPlan> PlanBatchesForTest(
        IReadOnlyList<Item> items, SizeBudget budget, int sourceW, int sourceH,
        int upscaleFactor = UpscaleFactor, int smallItemLongEdge = SmallItemLongEdge)
        => PlanBatches(items, budget, sourceW, sourceH, new Options(budget, upscaleFactor, smallItemLongEdge));

    /// <summary>
    /// 切片重绘的**默认尺寸上限：2K**（边长 ≤2048、面积 ≤4.19Mpx、16 对齐）。
    ///
    /// 依据：micu 的 gpt-image 2.5 **带参考图时官方禁用了 4K**（OpenAiImageProvider 里直接降级 2K），
    /// 而切片重绘必然带参考图（联络表就是 ref）。所以这条链的实际可用上限就是 2K：
    /// - 1:1 最大 2048×2048 = 4.19Mpx
    /// - 16:9 / 9:16 最大 2048×1152 / 1152×2048 = 2.36Mpx
    ///
    /// 别拿 atlas/fal 的 3840 当默认——那是它们自己的上限，不是这条链的。
    /// 真要更大，得显式传预算，且必须先确认该模型在带参考图时真的允许。
    /// </summary>
    public static readonly SizeBudget DefaultBudget = new(0, 2048, 1_048_576, 4_194_304, 16);
}
