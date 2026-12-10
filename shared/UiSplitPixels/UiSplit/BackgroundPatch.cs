using System;
using System.Collections.Generic;
using System.Linq;
using SkiaSharp;

namespace SpritePipeline.Core.UiSplit;

/// <summary>
/// GH_CropRestore 的遮罩口径（读自工作流模板，单源：`ComfyUiImageProvider.ReadCropRestoreMask`）。
/// ExpandPct = 「遮罩扩展百分比」，FeatherPct = 「遮罩羽化百分比」，单位 %，基准见 <see cref="PasteShape.Of"/>。
/// </summary>
public sealed record CropRestoreMask(double ExpandPct, double FeatherPct);

/// <summary>
/// 元素的遮罩口径，分两层：
/// 1. 工作流遮罩形状 <see cref="Shape"/> = 元素自身框（rect / ellipse）按 <see cref="MaskGrowPx"/> 向外扩（配置 maskGrowPxDefault，单源在 providers.json）。
///    送进工作流的移除/抠图遮罩就是这个形状，模型实际改写的范围也落在它之内。
/// 2. GH_CropRestore 的外扩 <see cref="GrowPx"/> / 羽化 <see cref="FeatherPx"/> 再叠在这个形状外面（基准 = 外扩后的形状）。
/// 形状内 = 全量；形状外 GrowPx 之内 = 全量；再往外 FeatherPx 线性淡出到 0。
/// 现在只用于两处：挖邻居时的工作流内扩张上限（<see cref="Reach"/>，见 <see cref="BboxMask.RenderCarved"/>），
/// 以及局部编辑的目标范围权重（<see cref="Edit"/> 的 Weight）。抠图采纳的底图贴回按发图同源的移除外扩框（RemoveMask）执行，
/// 重抠（智能重建）不用它的形状：重建画面的范围见 <see cref="BackgroundPatch.SmartRebuild"/>。
/// </summary>
/// <param name="Element">元素自身框（不外扩）。</param>
/// <param name="Ellipse">形状是否椭圆（框内切椭圆；外扩后长短半轴各加同样的像素）。</param>
/// <param name="MaskGrowPx">工作流遮罩形状在元素框外扩的像素（0 = 不外扩）。</param>
/// <param name="GrowPx">GH_CropRestore 外扩像素（叠在工作流遮罩形状之外）。</param>
/// <param name="FeatherPx">GH_CropRestore 羽化像素。</param>
public readonly record struct PasteShape(BboxMask.Box Element, bool Ellipse, int MaskGrowPx, double GrowPx, double FeatherPx)
{
    /// <summary>工作流遮罩形状（元素框外扩 MaskGrowPx 之后）。</summary>
    public BboxMask.Box Shape => Element.Inflate(MaskGrowPx);

    /// <summary>
    /// 工作流内部再扩张的最大像素（外扩 + 羽化，向上取整）。挖邻居时用它保证工作流扩张后也碰不到邻居框（见 <see cref="BboxMask.RenderCarved"/>）。
    /// </summary>
    public int Reach => (int)Math.Ceiling(GrowPx + FeatherPx);

    /// <summary>
    /// 元素的遮罩口径。外扩后的形状 = 元素框外扩 maskGrowPx；GH_CropRestore 百分比的基准 = 外扩后形状的短边
    /// （推断：GH_CropRestore 没有可读源码，按「相对裁剪区域短边」的通用做法落在形状上；依据见 devlog）。
    /// </summary>
    public static PasteShape Of(BboxMask.Box element, bool ellipse, CropRestoreMask mask, int maskGrowPx)
    {
        if (element.W <= 0 || element.H <= 0) throw new InvalidOperationException($"元素框为空: {element.W}x{element.H}");
        if (maskGrowPx < 0) throw new InvalidOperationException($"遮罩外扩像素不能为负: {maskGrowPx}");
        var shape = element.Inflate(maskGrowPx);
        var shortSide = Math.Min(shape.W, shape.H);
        return new PasteShape(element, ellipse, maskGrowPx, shortSide * mask.ExpandPct / 100.0, shortSide * mask.FeatherPct / 100.0);
    }

    /// <summary>像素中心处的权重（0..1）：形状内 / 外扩之内 = 1，羽化带线性淡出，再往外 = 0。</summary>
    public double Weight(int x, int y)
    {
        double px = x + 0.5, py = y + 0.5;
        var s = Shape;
        double d; // 到工作流遮罩形状的距离：形状内为负/零
        if (Ellipse)
        {
            var a = s.W / 2.0;
            var b = s.H / 2.0;
            var cx = s.X + a;
            var cy = s.Y + b;
            var q = Math.Sqrt(Math.Pow((px - cx) / a, 2) + Math.Pow((py - cy) / b, 2));
            d = (q - 1) * Math.Min(a, b);
        }
        else
        {
            var dx = Math.Max(Math.Max(s.X - px, 0), px - s.Right);
            var dy = Math.Max(Math.Max(s.Y - py, 0), py - s.Bottom);
            d = Math.Sqrt(dx * dx + dy * dy);
        }
        if (FeatherPx <= 0) return d <= GrowPx ? 1 : 0;
        return Math.Clamp((GrowPx + FeatherPx - d) / FeatherPx, 0, 1);
    }
}

/// <summary>
/// 抠图 / 重抠结果合回工作背景图层的唯一像素规则（抠图与采纳分离，领域冲突统一在贴回工作背景图层时处理）。
///
/// 统一采纳流程（不区分首采/二采）：
/// 1. 若本元素曾写过工作背景图层，先 <see cref="UndoPatch"/> 平滑撤掉上次写入（有旧改动框时只扫旧框外扩 2px）；
/// 2. 按发图同源的移除外扩框（RemoveMask）平滑贴回新移除结果（<c>weight = 1.0, threeWay: false</c>；与抠图产物 alpha 完全解耦，窗外零扫描）；
/// 3. <see cref="ProtectWorkingBackground"/> 保护工作背景图层：在本次改动与其它已采纳元素领域相交、
///    且不在本元素自身抠图轮廓内的像素上，把贴回前当前干净的工作背景图层柔和保回。
/// - 局部编辑（ui_split_edit）与智能重建移除步：目标框（含 GH_CropRestore 外扩+羽化）内三方比较。
/// </summary>
public static class BackgroundPatch
{
    /// <summary>
    /// 「工作流改过」的通道差阈值（0–255）。理由：实测遮罩外结果与输入逐像素完全相同（差为 0），
    /// 阈值只用来吸收遮罩带内的编码舍入（±1–2 级）；取 3 留一点余量，再大会漏掉边缘真实的改动。
    /// </summary>
    public const int ChangedChannelThreshold = 3;

    /// <summary>已采纳元素领域保护的缺省单调灰度外扩像素（向外推 1px 护住邻接柔边，且权值单调递减不拉硬圈）。</summary>
    public const int DefaultDomainProtectGrowPx = 1;

    /// <summary>
    /// 其它已采纳元素的领域描述符（用于 <see cref="ProtectWorkingBackground"/>）：
    /// CutoutPng + LayerBox 齐全时将智能图层按画布落位框缩放到 1:1 画布像素并做灰度单调外扩；老记录缺抠图/落位框时退回 Rect 矩形领域。
    /// </summary>
    public readonly record struct DomainProtector(
        byte[]? CutoutPng, BboxMask.Box? LayerBox, BboxMask.Box Rect, int AlphaGrowPx = DefaultDomainProtectGrowPx);

    /// <summary>三方比较的结果：合成后的底图，以及实际搬动像素的外接框（没有搬动则 Changed = null）。</summary>
    public readonly record struct PasteResult(byte[] Image, BboxMask.Box? Changed);

    /// <summary>
    /// 把工作流的改动搬到当前底图上（采用的唯一合成路径）。
    /// </summary>
    /// <param name="current">当前底图（被搬入的目标）。</param>
    /// <param name="input">该次任务实际送进工作流的输入图。</param>
    /// <param name="output">工作流输出的整帧结果。</param>
    /// <param name="window">补图范围的包围框：只在它之内考虑搬运（窗口外一律不碰）。</param>
    /// <param name="weight">像素权重（0..1）：0 = 不动；1 = 整搬；中间值按 current·(1−w)+补图·w 混合。</param>
    /// <param name="threeWay">
    /// false = 不看当前底图：工作流改过即按权重搬（用于替换本元素的重扣再采 / 回采历史）；
    /// true = 三方并发保护：工作流改过 且 当前底图仍等于输入图才搬，先采用者保留（用于首次并发采纳 / 局部编辑 / 智能重建步骤）。
    /// </param>
    public static PasteResult PasteChanged(byte[] current, byte[] input, byte[] output,
        BboxMask.Box window, Func<int, int, double> weight, bool threeWay, bool forceWindow = false)
    {
        using var curBmp = SKBitmap.Decode(current) ?? throw new InvalidOperationException("当前底图无法解码");
        using var inBmp = SKBitmap.Decode(input) ?? throw new InvalidOperationException("任务输入图无法解码");
        using var outBmp = SKBitmap.Decode(output) ?? throw new InvalidOperationException("结果底图无法解码");
        if (inBmp.Width != curBmp.Width || inBmp.Height != curBmp.Height
            || outBmp.Width != curBmp.Width || outBmp.Height != curBmp.Height)
            throw new InvalidOperationException(
                $"底图/输入/结果尺寸不一致（当前 {curBmp.Width}x{curBmp.Height}，输入 {inBmp.Width}x{inBmp.Height}，结果 {outBmp.Width}x{outBmp.Height}），无法按改动搬运");
        if (window.ClampTo(curBmp.Width, curBmp.Height) is not { } win)
            throw new InvalidOperationException($"补图范围 ({window.X},{window.Y},{window.W}x{window.H}) 完全落在底图之外");

        using var output2 = curBmp.Copy();
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = win.Y; y < win.Bottom; y++)
        {
            for (var x = win.X; x < win.Right; x++)
            {
                var w = weight(x, y);
                if (w <= 0) continue; // 范围外：不搬，不管工作流改没改

                var o = outBmp.GetPixel(x, y);
                var i = inBmp.GetPixel(x, y);
                // 逐像素平滑搬运：
                // - threeWay=false（元素采纳，窗已锁死在移除链外扩框 RemoveMask 内）：只要 o != i 就按平滑权重搬，
                //   绝不拿「色差 <= 3」做 0/1 硬切把羽化外沿切碎成 1x1 实心麻子；
                // - threeWay=true（局部编辑 / 智能重建步骤）：若当前底图已被别处改过（diff > 3）则按软衰减保护，避免 3↔4 跳变锯齿。
                if (!forceWindow && o == i) continue;
                var cur = curBmp.GetPixel(x, y);
                var effW = w;
                if (!forceWindow && threeWay)
                {
                    var curDiff = MaxDiff(cur, i);
                    if (curDiff > ChangedChannelThreshold) continue;
                    // 工作流自身改动 ≤ 阈值时仅在 threeWay 路径跳过编码抖动
                    if (MaxDiff(o, i) <= ChangedChannelThreshold) continue;
                }

                var v = effW >= 1 ? o : Mix(cur, o, effW);
                if (v == cur) continue;
                output2.SetPixel(x, y, v);
                // Changed 外接框只计入真实可见改动（> ChangedChannelThreshold），防编码微抖撑大框。
                if (MaxDiff(v, cur) > ChangedChannelThreshold)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }

        using var image = SKImage.FromBitmap(output2);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("贴回结果编码失败");
        var changed = maxX < 0 ? (BboxMask.Box?)null : new BboxMask.Box(minX, minY, maxX - minX + 1, maxY - minY + 1);
        return new PasteResult(data.ToArray(), changed);
    }

    /// <summary>
    /// 撤销某元素上一次采纳对底图的写入（重扣再采 / 回采历史的前置回滚步）：
    /// - 只要上次采纳改过该像素（before != after），就纳入撤销（连羽化外圈 1~3 级微差也彻底撤干净，不留实心麻子）；
    /// - 并发保护采用平滑软过渡而非 0/1 硬开关：
    ///   <c>MaxDiff(current, after) &lt;= 3</c> → 100% 恢复为 <paramref name="before"/>；
    ///   <c>3..15</c> → 线性淡出撤回权重（消除交界处 3↔4 跳变啃出的实心像素锯齿）；
    ///   <c>&gt;= 15</c> → 0%（说明后续别的元素或局部编辑改过它，原样保留）；
    /// - 传入 <paramref name="window"/> 时优先只扫描该窗口（钳入画布），避免无谓全帧扫描；null 时退回整帧扫描。
    /// </summary>
    public static PasteResult UndoPatch(byte[] current, byte[] before, byte[] after, BboxMask.Box? window = null)
    {
        using var curBmp = DecodeOrThrow(current, "当前底图");
        using var beforeBmp = DecodeOrThrow(before, "上次采纳前底图快照");
        using var afterBmp = DecodeOrThrow(after, "上次采纳后底图快照");
        var w = curBmp.Width;
        var h = curBmp.Height;
        if (beforeBmp.Width != w || beforeBmp.Height != h || afterBmp.Width != w || afterBmp.Height != h)
            throw new InvalidOperationException(
                $"回滚底图尺寸不一致（当前 {w}x{h}，采纳前 {beforeBmp.Width}x{beforeBmp.Height}，采纳后 {afterBmp.Width}x{afterBmp.Height}）");

        var scan = window is { } win
            ? win.ClampTo(w, h)
            : new BboxMask.Box(0, 0, w, h);
        if (scan is not { } s) return new PasteResult(current, null);

        const int SoftProtectEnd = 15;
        var curPixels = curBmp.Pixels;
        var beforePixels = beforeBmp.Pixels;
        var afterPixels = afterBmp.Pixels;
        var outPixels = (SKColor[])curPixels.Clone();
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = s.Y; y < s.Bottom; y++)
        {
            var row = y * w;
            for (var x = s.X; x < s.Right; x++)
            {
                var i = row + x;
                if (beforePixels[i] == afterPixels[i]) continue;
                var curDiff = MaxDiff(curPixels[i], afterPixels[i]);
                if (curDiff >= SoftProtectEnd) continue;
                var undoW = curDiff <= ChangedChannelThreshold
                    ? 1.0
                    : (SoftProtectEnd - curDiff) / (double)(SoftProtectEnd - ChangedChannelThreshold);
                var v = undoW >= 1.0 ? beforePixels[i] : Mix(curPixels[i], beforePixels[i], undoW);
                if (v == outPixels[i]) continue;
                outPixels[i] = v;
                if (MaxDiff(v, curPixels[i]) > ChangedChannelThreshold)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < 0) return new PasteResult(current, null);
        using var output = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        output.Pixels = outPixels;
        using var image = SKImage.FromBitmap(output);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("回滚结果编码失败");
        return new PasteResult(data.ToArray(), new BboxMask.Box(minX, minY, maxX - minX + 1, maxY - minY + 1));
    }

    /// <summary>
    /// 智能重建（重抠画面）：素材从作业开工原图取，按「原图 + 同层及更高层的已采用元素（保持已移除的样子）」重建窗口内的画面。
    /// 窗口内每像素：value = original(p)；依次遍历 occluders（调用方按采用时刻升序传入），若某个遮挡者在 p 上改过
    /// （MaxDiff(Before,After) &gt; <see cref="ChangedChannelThreshold"/>），value = its After(p)（后者覆盖前者）。
    /// 窗口外 = current。只用于重建画面，不写回底图（采用时由调用方只换图层、不改底图）。
    /// 用户原话（2026-11-16）：「素材应该从原图上取」「应该把下面的按钮也体现出来」。
    /// </summary>
    /// <param name="current">当前底图（窗口外保持它）。</param>
    /// <param name="original">作业开工原图（素材来源）。</param>
    /// <param name="occluders">遮挡者 (采用前, 采用后)，按采用时刻升序。</param>
    /// <param name="window">重建范围（与画布的交集外，像素不动）。</param>
    public static byte[] SmartRebuild(byte[] current, byte[] original,
        IReadOnlyList<(byte[] Before, byte[] After)> occluders, BboxMask.Box window)
    {
        using var curBmp = DecodeOrThrow(current, "当前底图");
        using var origBmp = DecodeOrThrow(original, "开工原图");
        var w = curBmp.Width;
        var h = curBmp.Height;
        if (origBmp.Width != w || origBmp.Height != h)
            throw new InvalidOperationException(
                $"智能重建的底图尺寸不一致（当前 {w}x{h}，开工原图 {origBmp.Width}x{origBmp.Height}），无法重建画面");

        var decoded = new List<(SKBitmap Before, SKBitmap After)>(occluders.Count);
        try
        {
            foreach (var (beforeBytes, afterBytes) in occluders)
            {
                var b = DecodeOrThrow(beforeBytes, "遮挡者采用前底图");
                var a = DecodeOrThrow(afterBytes, "遮挡者采用后底图");
                decoded.Add((b, a));
                if (b.Width != w || b.Height != h || a.Width != w || a.Height != h)
                    throw new InvalidOperationException(
                        $"遮挡者底图尺寸与当前底图 {w}x{h} 不一致（采用前 {b.Width}x{b.Height}，采用后 {a.Width}x{a.Height}），无法智能重建");
            }

            // 整块读写像素（不逐像素 GetPixel）：图可能很大、元素很多。
            var outPixels = (SKColor[])curBmp.Pixels.Clone();
            var origPixels = origBmp.Pixels;
            var clipped = window.ClampTo(w, h);
            if (clipped is { } win)
            {
                var occPixels = decoded.Select(o => (o.Before.Pixels, o.After.Pixels)).ToList();
                for (var y = win.Y; y < win.Bottom; y++)
                {
                    for (var x = win.X; x < win.Right; x++)
                    {
                        var i = y * w + x;
                        var value = origPixels[i];
                        foreach (var (bp, ap) in occPixels)
                            if (MaxDiff(bp[i], ap[i]) > ChangedChannelThreshold) value = ap[i];
                        outPixels[i] = value;
                    }
                }
            }

            using var output = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            output.Pixels = outPixels;
            using var image = SKImage.FromBitmap(output);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("智能重建编码失败");
            return data.ToArray();
        }
        finally
        {
            foreach (var (b, a) in decoded) { b.Dispose(); a.Dispose(); }
        }
    }

    /// <summary>
    /// 工作背景图层的领域保护（统一采纳流程的最后一步）：
    /// 在本次贴回改写到的范围（<paramref name="dirtyBox"/>）内，若踩进其它已采纳元素的领域、且不在当前元素自身抠图轮廓内，
    /// 则按单调递减的领域权重把 <paramref name="protectRef"/>（贴回前当前干净的工作背景图层）柔和保回：
    /// - 保护对象是「当前干净的工作背景图层」，绝不翻其它元素当年的旧快照；
    /// - 智能图层高清像素与画布落位框尺寸解耦：先缩放到 1:1 画布落位尺寸再定位领域，绝不因尺寸不同报错；
    /// - 领域外扩用 8 邻域灰度最大值膨胀（<see cref="DilateAlphaGrayscale"/>），外沿单调递减到 0，不拉 1px 实心硬圈；
    /// - 当前元素自身轮廓（alpha &gt;= 32 全量放行，0..32 平滑过渡）不受领域保护阻挡，下层底板仍能整块清干净；
    /// - 远端不相交元素零解码、零触碰，返回外接框只反映相对 <paramref name="beforePaste"/> 的净改动。
    /// </summary>
    public static PasteResult ProtectWorkingBackground(
        byte[] protectRef, byte[] beforePaste, byte[] pasted, BboxMask.Box dirtyBox,
        byte[] currentCutoutPng, BboxMask.Box currentLayerBox,
        IReadOnlyList<DomainProtector> protectors)
    {
        if (protectors.Count == 0)
            return new PasteResult(pasted, DiffBox(beforePaste, pasted));

        using var refBmp = DecodeOrThrow(protectRef, "保护基准工作底图");
        using var beforeBmp = DecodeOrThrow(beforePaste, "贴回前工作底图");
        using var pastedBmp = DecodeOrThrow(pasted, "贴回后工作底图");
        var w = pastedBmp.Width;
        var h = pastedBmp.Height;
        if (refBmp.Width != w || refBmp.Height != h || beforeBmp.Width != w || beforeBmp.Height != h)
            throw new InvalidOperationException(
                $"领域保护底图尺寸不一致（基准 {refBmp.Width}x{refBmp.Height}，贴回前 {beforeBmp.Width}x{beforeBmp.Height}，贴回后 {w}x{h}）");

        var clampedDirty = dirtyBox.ClampTo(w, h);
        if (clampedDirty is not { } dirty)
            return new PasteResult(pasted, null);

        // 先按包围框筛出真正与本次改动相交的领域保护项，并计算总扫描交集框。
        var intersecting = new List<(DomainProtector Protector, BboxMask.Box DomainBox, BboxMask.Box Inter)>();
        int scanMinX = int.MaxValue, scanMinY = int.MaxValue, scanMaxX = -1, scanMaxY = -1;
        foreach (var p in protectors)
        {
            var rawBox = p.CutoutPng != null && p.LayerBox is { W: > 0, H: > 0 } lb
                ? lb.Inflate(Math.Max(0, p.AlphaGrowPx))
                : p.Rect;
            if (rawBox.ClampTo(w, h) is not { } clampedDomain) continue;
            if (IntersectBox(clampedDomain, dirty) is not { } inter) continue;
            intersecting.Add((p, rawBox, inter));
            if (inter.X < scanMinX) scanMinX = inter.X;
            if (inter.Y < scanMinY) scanMinY = inter.Y;
            if (inter.Right > scanMaxX) scanMaxX = inter.Right;
            if (inter.Bottom > scanMaxY) scanMaxY = inter.Bottom;
        }
        if (intersecting.Count == 0)
            return new PasteResult(pasted, DiffBox(beforeBmp.Pixels, pastedBmp.Pixels, w, h));

        var scanBox = new BboxMask.Box(scanMinX, scanMinY, scanMaxX - scanMinX, scanMaxY - scanMinY);
        var neighborMask = new byte[scanBox.W * scanBox.H];

        // 汇总所有相交已采纳元素的领域遮罩（像素级取最大，自然并集、不叠加过曝）。
        foreach (var (p, _, inter) in intersecting)
        {
            if (p.CutoutPng != null && p.LayerBox is { W: > 0, H: > 0 } lb)
            {
                var grow = Math.Max(0, p.AlphaGrowPx);
                var alpha = ExtractCanvasAlpha(p.CutoutPng, lb, grow, "已采纳元素抠图产物");
                var padW = lb.W + grow * 2;
                var originX = lb.X - grow;
                var originY = lb.Y - grow;
                for (var y = inter.Y; y < inter.Bottom; y++)
                {
                    var sy = y - originY;
                    if (sy < 0 || sy >= lb.H + grow * 2) continue;
                    var srcRow = sy * padW;
                    var dstRow = (y - scanBox.Y) * scanBox.W;
                    for (var x = inter.X; x < inter.Right; x++)
                    {
                        var sx = x - originX;
                        if (sx < 0 || sx >= padW) continue;
                        var a = alpha[srcRow + sx];
                        var di = dstRow + (x - scanBox.X);
                        if (a > neighborMask[di]) neighborMask[di] = a;
                    }
                }
            }
            else
            {
                for (var y = inter.Y; y < inter.Bottom; y++)
                {
                    var dstRow = (y - scanBox.Y) * scanBox.W;
                    for (var x = inter.X; x < inter.Right; x++)
                        neighborMask[dstRow + (x - scanBox.X)] = 255;
                }
            }
        }

        // 当前元素的自身抠图轮廓（1:1 画布落位尺寸）：本元素自身轮廓内全量放行，绝不阻挡自己清理底板/元素本体。
        var selfAlpha = currentLayerBox is { W: > 0, H: > 0 }
            ? ExtractCanvasAlpha(currentCutoutPng, currentLayerBox, 0, "当前元素抠图产物")
            : Array.Empty<byte>();

        var refPixels = refBmp.Pixels;
        var beforePixels = beforeBmp.Pixels;
        var pastedPixels = pastedBmp.Pixels;
        var outPixels = (SKColor[])pastedPixels.Clone();
        var touched = false;

        for (var y = scanBox.Y; y < scanBox.Bottom; y++)
        {
            var maskRow = (y - scanBox.Y) * scanBox.W;
            var imgRow = y * w;
            var inSelfY = y >= currentLayerBox.Y && y < currentLayerBox.Bottom;
            var selfRow = inSelfY ? (y - currentLayerBox.Y) * currentLayerBox.W : 0;
            for (var x = scanBox.X; x < scanBox.Right; x++)
            {
                var na = neighborMask[maskRow + (x - scanBox.X)];
                if (na == 0) continue;
                var i = imgRow + x;
                if (outPixels[i] == refPixels[i]) continue;

                byte sa = 0;
                if (inSelfY && x >= currentLayerBox.X && x < currentLayerBox.Right)
                    sa = selfAlpha[selfRow + (x - currentLayerBox.X)];
                // 当前元素轮廓内（alpha >= 32）完全放行；0..32 平滑过渡，避免 0/1 阶跃。
                var selfBody = Math.Clamp(sa / 32.0, 0.0, 1.0);
                var effProtect = (na / 255.0) * (1.0 - selfBody);
                if (effProtect <= 0) continue;

                var v = effProtect >= 1.0 ? refPixels[i] : Mix(outPixels[i], refPixels[i], effProtect);
                if (v == outPixels[i]) continue;
                outPixels[i] = v;
                touched = true;
            }
        }

        if (!touched)
            return new PasteResult(pasted, DiffBox(beforePixels, pastedPixels, w, h));

        using var output = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        output.Pixels = outPixels;
        using var image = SKImage.FromBitmap(output);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("领域保护结果编码失败");
        return new PasteResult(data.ToArray(), DiffBox(beforePixels, outPixels, w, h));
    }

    /// <summary>
    /// 8 邻域灰度最大值膨胀（形态学单调膨胀）：每次把周围 3x3 最大 alpha 向外推 1px，
    /// 保证半透明柔边向外严格单调递减到 0，绝不把边缘拉成 255 实心硬圈。
    /// </summary>
    public static byte[] DilateAlphaGrayscale(byte[] alpha, int width, int height, int growPx)
    {
        if (growPx <= 0 || width <= 0 || height <= 0) return (byte[])alpha.Clone();
        var cur = (byte[])alpha.Clone();
        var next = new byte[cur.Length];
        for (var step = 0; step < growPx; step++)
        {
            for (var y = 0; y < height; y++)
            {
                var y0 = Math.Max(0, y - 1);
                var y1 = Math.Min(height - 1, y + 1);
                var dstRow = y * width;
                for (var x = 0; x < width; x++)
                {
                    var x0 = Math.Max(0, x - 1);
                    var x1 = Math.Min(width - 1, x + 1);
                    byte maxA = 0;
                    for (var ny = y0; ny <= y1; ny++)
                    {
                        var nr = ny * width;
                        for (var nx = x0; nx <= x1; nx++)
                        {
                            var v = cur[nr + nx];
                            if (v > maxA) maxA = v;
                        }
                    }
                    next[dstRow + x] = maxA;
                }
            }
            (cur, next) = (next, cur);
        }
        return cur;
    }

    /// <summary>
    /// 提取抠图产物映射到画布 1:1 落位框后的 alpha 阵列，四周补 padPx 零边并做灰度单调膨胀。
    /// 高清智能图层（像素尺寸 ≠ 落位框尺寸）自动按画布落位框线性缩放到 1:1 对位。
    /// </summary>
    static byte[] ExtractCanvasAlpha(byte[] cutoutPng, BboxMask.Box layerBox, int growPx, string what)
    {
        using var decoded = DecodeOrThrow(cutoutPng, what);
        using var resized = decoded.Width == layerBox.W && decoded.Height == layerBox.H
            ? null
            : ResizeUnpremul(decoded, layerBox.W, layerBox.H);
        var src = resized ?? decoded;
        var pixels = src.Pixels;
        var padW = layerBox.W + growPx * 2;
        var padH = layerBox.H + growPx * 2;
        var alpha = new byte[padW * padH];
        for (var y = 0; y < layerBox.H; y++)
        {
            var srcRow = y * layerBox.W;
            var dstRow = (y + growPx) * padW + growPx;
            for (var x = 0; x < layerBox.W; x++)
                alpha[dstRow + x] = pixels[srcRow + x].Alpha;
        }
        return growPx > 0 ? DilateAlphaGrayscale(alpha, padW, padH, growPx) : alpha;
    }

    static SKBitmap ResizeUnpremul(SKBitmap src, int w, int h)
    {
        var dst = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(src, new SKRect(0, 0, src.Width, src.Height), new SKRect(0, 0, w, h),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return dst;
    }

    static BboxMask.Box? IntersectBox(BboxMask.Box a, BboxMask.Box b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return right > left && bottom > top ? new BboxMask.Box(left, top, right - left, bottom - top) : null;
    }

    static BboxMask.Box? DiffBox(byte[] beforePng, byte[] afterPng)
    {
        using var b = DecodeOrThrow(beforePng, "变动前底图");
        using var a = DecodeOrThrow(afterPng, "变动后底图");
        if (b.Width != a.Width || b.Height != a.Height) return null;
        return DiffBox(b.Pixels, a.Pixels, b.Width, b.Height);
    }

    static BboxMask.Box? DiffBox(SKColor[] beforePixels, SKColor[] afterPixels, int w, int h)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
        {
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                var i = row + x;
                if (MaxDiff(beforePixels[i], afterPixels[i]) <= ChangedChannelThreshold) continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
        }
        return maxX < 0 ? null : new BboxMask.Box(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    static SKBitmap DecodeOrThrow(byte[] png, string what)
        => SKBitmap.Decode(png) ?? throw new InvalidOperationException($"{what}无法解码");

    static int MaxDiff(SKColor a, SKColor b)
        => Math.Max(Math.Max(Math.Abs(a.Red - b.Red), Math.Abs(a.Green - b.Green)),
            Math.Max(Math.Abs(a.Blue - b.Blue), Math.Abs(a.Alpha - b.Alpha)));

    /// <summary>逐通道线性混合（Bgra8888 unpremul，四通道都按同一权重混，避免 alpha 与颜色不同步）。</summary>
    static SKColor Mix(SKColor b, SKColor p, double w)
    {
        byte L(byte from, byte to) => (byte)Math.Clamp(Math.Round(from + (to - from) * w), 0, 255);
        return new SKColor(L(b.Red, p.Red), L(b.Green, p.Green), L(b.Blue, p.Blue), L(b.Alpha, p.Alpha));
    }
}
