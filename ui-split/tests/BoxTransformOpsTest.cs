using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using SpritePipeline.Core.UiSplit;
using Xunit;

namespace UiSplitServer.Tests;

public class BoxTransformOpsTest
{
    // ─────────────────────────── 9 方位 Anchor 缩放 ───────────────────────────

    [Theory]
    [InlineData(null, 100, 100)]           // 缺省 = top-left
    [InlineData("top-left", 100, 100)]
    [InlineData("top", 80, 100)]           // (200 - 240) * 0.5 = -20
    [InlineData("top-right", 60, 100)]     // 200 - 240 = -40
    [InlineData("left", 100, 90)]          // (100 - 120) * 0.5 = -10
    [InlineData("center", 80, 90)]
    [InlineData("right", 60, 90)]
    [InlineData("bottom-left", 100, 80)]   // 100 - 120 = -20
    [InlineData("bottom", 80, 80)]
    [InlineData("bottom-right", 60, 80)]
    public void Resize_AllNineAnchors_GrowByDwDh(string? anchor, int expectedX, int expectedY)
    {
        var cur = new LayoutRect(100, 100, 200, 100);
        var res = BoxTransformOps.Apply(cur, new BoxTransform(Dw: 40, Dh: 20, Anchor: anchor), 1000, 1000);
        Assert.Equal(new LayoutRect(expectedX, expectedY, 240, 120), res);
    }

    [Fact]
    public void Resize_Shrink_CenterAnchor_KeepsCenter()
    {
        var cur = new LayoutRect(100, 200, 200, 100);
        var res = BoxTransformOps.Apply(cur, new BoxTransform(W: 120, H: 60, Anchor: "center"), 1000, 1000);
        Assert.Equal(new LayoutRect(140, 220, 120, 60), res);
    }

    [Theory]
    [InlineData(0, 100, null, null)]
    [InlineData(100, -10, null, null)]
    [InlineData(null, null, -200, null)]
    [InlineData(null, null, null, -150)]
    public void Resize_NonPositiveResult_ThrowsExplicitError(int? w, int? h, int? dw, int? dh)
    {
        var cur = new LayoutRect(100, 100, 200, 100);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            BoxTransformOps.Apply(cur, new BoxTransform(W: w, H: h, Dw: dw, Dh: dh), 1000, 1000));
        Assert.Contains("必须大于 0", ex.Message);
    }

    [Fact]
    public void Resize_UnknownAnchor_ThrowsEvenWithoutSizeChange()
    {
        var cur = new LayoutRect(10, 10, 50, 50);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            BoxTransformOps.Apply(cur, new BoxTransform(Anchor: "middle-top"), 1000, 1000));
        Assert.Contains("未知 anchor", ex.Message);
    }

    // ─────────────────────────── Align（画布对齐 & 相对元素定位） ───────────────────────────

    [Theory]
    [InlineData("left", 16, 16, 300)]
    [InlineData("right", 16, 784, 300)]       // 1000 - 200 - 16
    [InlineData("top", 24, 300, 24)]
    [InlineData("bottom", 24, 300, 676)]      // 800 - 100 - 24
    [InlineData("center-x", 0, 400, 300)]     // (1000 - 200) / 2
    [InlineData("center-y", 0, 300, 350)]     // (800 - 100) / 2
    [InlineData("center", 0, 400, 350)]
    public void Align_ToCanvas_WithMargin(string align, int margin, int expectedX, int expectedY)
    {
        var cur = new LayoutRect(300, 300, 200, 100);
        var res = BoxTransformOps.Apply(cur, new BoxTransform(Align: align, Margin: margin), 1000, 800);
        Assert.Equal(new LayoutRect(expectedX, expectedY, 200, 100), res);
    }

    [Theory]
    [InlineData("left", 10, 210, 50)]         // ref.X + 10
    [InlineData("right", 10, 390, 50)]        // 200 + 300 - 100 - 10
    [InlineData("top", 10, 50, 310)]          // ref.Y + 10
    [InlineData("bottom", 10, 50, 410)]       // 300 + 200 - 80 - 10
    [InlineData("center-x", 0, 300, 50)]      // 200 + (300 - 100) / 2
    [InlineData("center-y", 0, 50, 360)]      // 300 + (200 - 80) / 2
    [InlineData("center", 0, 300, 360)]
    [InlineData("above", 12, 50, 208)]        // ref.Y - h - 12 = 300 - 80 - 12
    [InlineData("below", 12, 50, 512)]        // ref.Y + ref.H + 12 = 300 + 200 + 12
    [InlineData("left-of", 12, 88, 50)]       // ref.X - w - 12 = 200 - 100 - 12
    [InlineData("right-of", 12, 512, 50)]     // ref.X + ref.W + 12 = 200 + 300 + 12
    public void Align_RelativeToElement_AllModes(string align, int margin, int expectedX, int expectedY)
    {
        var cur = new LayoutRect(50, 50, 100, 80);
        var rel = new LayoutRect(200, 300, 300, 200);
        var res = BoxTransformOps.Apply(cur, new BoxTransform(Align: align, Margin: margin), 1000, 1000, rel);
        Assert.Equal(new LayoutRect(expectedX, expectedY, 100, 80), res);
    }

    [Theory]
    [InlineData("above")]
    [InlineData("below")]
    [InlineData("left-of")]
    [InlineData("right-of")]
    public void Align_RelativeOnlyModes_WithoutRelativeRect_Throws(string align)
    {
        var cur = new LayoutRect(100, 100, 100, 80);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            BoxTransformOps.Apply(cur, new BoxTransform(Align: align), 1000, 1000));
        Assert.Contains("需要参考元素", ex.Message);
    }

    [Fact]
    public void Align_UnknownMode_Throws()
    {
        var cur = new LayoutRect(10, 10, 50, 50);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            BoxTransformOps.Apply(cur, new BoxTransform(Align: "diagonal"), 1000, 1000));
        Assert.Contains("未知 align", ex.Message);
    }

    // ─────────────────────────── 平移 & 固定顺序验证 ───────────────────────────

    [Fact]
    public void Translate_CombinesDirectionalAndDelta()
    {
        var cur = new LayoutRect(100, 200, 80, 60);
        // dx = 5 + 30 - 10 = +25; dy = -4 + 50 - 20 = +26
        var res = BoxTransformOps.Apply(cur, new BoxTransform(Up: 20, Down: 50, Left: 10, Right: 30, Dx: 5, Dy: -4), 1000, 1000);
        Assert.Equal(new LayoutRect(125, 226, 80, 60), res);
    }

    [Fact]
    public void FixedOrder_AlignThenSizeThenTranslate()
    {
        // 初始 (10,10, 100x50)，画布 1000x800
        // ① Align="center" -> (450, 375, 100x50)
        // ② Dw=+40, Dh=+20, Anchor="center" -> (430, 365, 140x70)
        // ③ Up=15, Right=10 -> (440, 350, 140x70)
        var cur = new LayoutRect(10, 10, 100, 50);
        var res = BoxTransformOps.Apply(
            cur,
            new BoxTransform(Align: "center", Dw: 40, Dh: 20, Anchor: "center", Up: 15, Right: 10),
            1000,
            800);
        Assert.Equal(new LayoutRect(440, 350, 140, 70), res);
    }

    // ─────────────────────────── 边界越界报错与钳制 ───────────────────────────

    [Fact]
    public void OutOfBounds_ClampFalse_ThrowsWithDirectionAndPixels()
    {
        var cur = new LayoutRect(10, 20, 200, 100);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            BoxTransformOps.Apply(cur, new BoxTransform(Left: 35, Up: 25, Clamp: false), 500, 400));
        Assert.Contains("左越界 25px", ex.Message);
        Assert.Contains("上越界 5px", ex.Message);

        var ex2 = Assert.Throws<InvalidOperationException>(() =>
            BoxTransformOps.Apply(cur, new BoxTransform(Right: 320, Down: 310, Clamp: false), 500, 400));
        Assert.Contains("右越界 30px", ex2.Message);
        Assert.Contains("下越界 30px", ex2.Message);
    }

    [Fact]
    public void OutOfBounds_ClampTrue_ClampsFlushToCanvasEdges()
    {
        var cur = new LayoutRect(10, 20, 200, 100);
        Assert.Equal(
            new LayoutRect(0, 0, 200, 100),
            BoxTransformOps.Apply(cur, new BoxTransform(Left: 50, Up: 50, Clamp: true), 500, 400));
        Assert.Equal(
            new LayoutRect(300, 300, 200, 100),
            BoxTransformOps.Apply(cur, new BoxTransform(Right: 600, Down: 600, Clamp: true), 500, 400));
        // 尺寸本身超出画布时，Clamp 压进画布内
        Assert.Equal(
            new LayoutRect(0, 0, 500, 400),
            BoxTransformOps.Apply(cur, new BoxTransform(W: 800, H: 600, Clamp: true), 500, 400));
    }

    [Fact]
    public void Overloads_UiSplitBbox_And_BboxMaskBox_ShareSingleImplementation()
    {
        var op = new BoxTransform(Align: "right-of", Margin: 16, Dw: 20, Anchor: "left", Down: 8);
        var relRect = new LayoutRect(100, 100, 200, 80);
        var expected = BoxTransformOps.Apply(new LayoutRect(0, 100, 100, 60), op, 1000, 1000, relRect);

        var bboxRes = BoxTransformOps.Apply(
            UiSplitBbox.From(0, 100, 100, 60), op, 1000, 1000, UiSplitBbox.From(100, 100, 200, 80));
        Assert.Equal((expected.X, expected.Y, expected.W, expected.H), (bboxRes.X, bboxRes.Y, bboxRes.W, bboxRes.H));

        var maskRes = BoxTransformOps.Apply(
            new BboxMask.Box(0, 100, 100, 60), op, 1000, 1000, new BboxMask.Box(100, 100, 200, 80));
        Assert.Equal((expected.X, expected.Y, expected.W, expected.H), (maskRes.X, maskRes.Y, maskRes.W, maskRes.H));
    }

    // ─────────────────────────── MossLayoutDoc 校验、序列化与 ApplyPatch ───────────────────────────

    [Fact]
    public void MossLayoutDoc_NormalizeAndValidate_AutoIds_And_RejectsDuplicates()
    {
        var doc = new MossLayoutDoc(
            1024, 768,
            new MossLayoutSummary("游戏主界面"),
            new[]
            {
                new MossLayoutItem("", "object", "背景板", new LayoutRect(0, 0, 1024, 768)),
                new MossLayoutItem("m01", "text", "标题", new LayoutRect(100, 40, 300, 80), Text: "开始游戏"),
                new MossLayoutItem("  ", "character", "主角立绘", new LayoutRect(500, 100, 400, 600)),
            });

        var norm = MossLayoutDoc.NormalizeAndValidate(doc);
        // 显式 m01 保留，缺失项跳过 m01 稳定分配 m02、m03
        Assert.Equal(new[] { "m02", "m01", "m03" }, norm.Items.Select(i => i.Id).ToArray());

        // 序列化/反序列化往返 + 中文直出无 \uXXXX
        var json = MossLayoutDoc.Serialize(norm);
        Assert.Contains("游戏主界面", json, StringComparison.Ordinal);
        Assert.Contains("开始游戏", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", json, StringComparison.OrdinalIgnoreCase);
        Assert.Null(MossLayoutDoc.ProblemOf(JsonNode.Parse(json)));

        var roundTrip = MossLayoutDoc.Read(json);
        Assert.Equal(norm.Width, roundTrip.Width);
        Assert.Equal(norm.Height, roundTrip.Height);
        Assert.Equal(norm.Summary.Caption, roundTrip.Summary.Caption);
        Assert.Equal(norm.Items.Count, roundTrip.Items.Count);
        for (var i = 0; i < norm.Items.Count; i++)
            Assert.Equal(norm.Items[i], roundTrip.Items[i]);

        // 重复 id 报错
        var dup = doc with
        {
            Items = new[]
            {
                new MossLayoutItem("m01", "object", "A", new LayoutRect(0, 0, 100, 100)),
                new MossLayoutItem("m01", "object", "B", new LayoutRect(10, 10, 100, 100)),
            },
        };
        var ex = Assert.Throws<InvalidOperationException>(() => MossLayoutDoc.NormalizeAndValidate(dup));
        Assert.Contains("重复的 item id", ex.Message);
    }

    [Fact]
    public void MossLayoutDoc_Validation_RejectsBadLabel_MissingText_NonPositiveRect()
    {
        var badLabel = new MossLayoutDoc(100, 100, new MossLayoutSummary("x"),
            new[] { new MossLayoutItem("m01", "panel", "c", new LayoutRect(0, 0, 50, 50)) });
        Assert.Throws<InvalidOperationException>(() => MossLayoutDoc.NormalizeAndValidate(badLabel));

        var noText = new MossLayoutDoc(100, 100, new MossLayoutSummary("x"),
            new[] { new MossLayoutItem("m01", "text", "c", new LayoutRect(0, 0, 50, 50), Text: "") });
        Assert.Throws<InvalidOperationException>(() => MossLayoutDoc.NormalizeAndValidate(noText));

        var badRect = new MossLayoutDoc(100, 100, new MossLayoutSummary("x"),
            new[] { new MossLayoutItem("m01", "object", "c", new LayoutRect(0, 0, 0, 50)) });
        Assert.Throws<InvalidOperationException>(() => MossLayoutDoc.NormalizeAndValidate(badRect));

        Assert.NotNull(MossLayoutDoc.ProblemOf(JsonNode.Parse("""{"summary":{},"items":[{"label":"text","caption":"x","rect":{"x":0,"y":0,"w":10,"h":10}}]}""")));
        Assert.Equal(MossLayoutDoc.Empty(), MossLayoutDoc.Read(null));
    }

    [Fact]
    public void MossLayoutDoc_ApplyPatch_FullLifecycle_AddUpdateMoveRemoveReorder()
    {
        var initial = new MossLayoutDoc(
            1024, 768,
            new MossLayoutSummary("HUD"),
            new[]
            {
                new MossLayoutItem("m01", "object", "top bar", new LayoutRect(0, 0, 1024, 80)),
                new MossLayoutItem("m02", "text", "play button", new LayoutRect(100, 200, 200, 60), Text: "PLAY"),
                new MossLayoutItem("m03", "object", "obsolete badge", new LayoutRect(800, 20, 60, 60)),
            });

        var result = MossLayoutDoc.ApplyPatch(initial, new LayoutPatchOps(
            Canvas: new LayoutCanvasPatch(1280, 720),
            Summary: new LayoutSummaryPatch(Caption: "Updated HUD", Canvas: "single"),
            Style: "flat",
            Vertical: false,
            Characters: new[] { "HERO: young knight" },
            Remove: new[] { "m03" },
            Add: new[]
            {
                new MossLayoutItem("", "text", "sub label", new LayoutRect(0, 0, 180, 40), Text: "START", Note: "副标题"),
            },
            Update: new[]
            {
                new LayoutItemUpdate("m01", Rect: new LayoutRect(0, 0, 1280, 80), Note: "顶栏"),
            },
            Move: new[]
            {
                new LayoutItemMove("m02", new BoxTransform(Align: "center")),
                // m03 已删，自动分配的 id 会填补空缺 m03；并把 m03 定位到 m02 正下方 16px + 居中
                new LayoutItemMove("m03", new BoxTransform(Align: "below", RelativeTo: "m02", Margin: 16)),
                new LayoutItemMove("m03", new BoxTransform(Align: "center-x", RelativeTo: "m02")),
            },
            Reorder: new[] { "m01", "m03", "m02" }));

        Assert.Equal(1024, result.BeforeWidth);
        Assert.Equal(768, result.BeforeHeight);
        Assert.Equal(1280, result.AfterWidth);
        Assert.Equal(720, result.AfterHeight);
        Assert.Equal(3, result.BeforeItemCount);
        Assert.Equal(3, result.AfterItemCount);

        var next = result.Doc;
        Assert.Equal("Updated HUD", next.Summary.Caption);
        Assert.Equal("flat", next.Style);
        Assert.False(next.Vertical);
        Assert.Equal(new[] { "HERO: young knight" }, next.Characters);
        Assert.Equal(new[] { "m01", "m03", "m02" }, next.Items.Select(i => i.Id).ToArray());

        var m02 = next.Items.Single(i => i.Id == "m02");
        Assert.Equal(new LayoutRect(540, 330, 200, 60), m02.Rect); // (1280-200)/2=540, (720-60)/2=330

        var m03 = next.Items.Single(i => i.Id == "m03");
        // m02 下方 16px: y = 330 + 60 + 16 = 406; 相对 m02 水平居中: x = 540 + (200-180)/2 = 550
        Assert.Equal(new LayoutRect(550, 406, 180, 40), m03.Rect);
        Assert.Contains("moved m02", result.SummaryText);
        Assert.Contains("canvas: 1024x768 -> 1280x720", result.SummaryText);
    }

    [Fact]
    public void MossLayoutDoc_ApplyPatch_InvalidOps_ThrowsExplicitErrors()
    {
        var doc = new MossLayoutDoc(
            800, 600,
            new MossLayoutSummary("HUD"),
            new[]
            {
                new MossLayoutItem("m01", "object", "A", new LayoutRect(0, 0, 100, 100)),
                new MossLayoutItem("m02", "object", "B", new LayoutRect(200, 0, 100, 100)),
            });

        // 删除不存在的 id
        Assert.Throws<InvalidOperationException>(() =>
            MossLayoutDoc.ApplyPatch(doc, new LayoutPatchOps(Remove: new[] { "m99" })));

        // 更新不存在的 id
        Assert.Throws<InvalidOperationException>(() =>
            MossLayoutDoc.ApplyPatch(doc, new LayoutPatchOps(Update: new[] { new LayoutItemUpdate("m99", Caption: "x") })));

        // Move 相对自身
        Assert.Throws<InvalidOperationException>(() =>
            MossLayoutDoc.ApplyPatch(doc, new LayoutPatchOps(
                Move: new[] { new LayoutItemMove("m01", new BoxTransform(Align: "right-of", RelativeTo: "m01")) })));

        // Move 相对不存在元素
        Assert.Throws<InvalidOperationException>(() =>
            MossLayoutDoc.ApplyPatch(doc, new LayoutPatchOps(
                Move: new[] { new LayoutItemMove("m01", new BoxTransform(Align: "right-of", RelativeTo: "m99")) })));

        // Reorder 缺少元素
        Assert.Throws<InvalidOperationException>(() =>
            MossLayoutDoc.ApplyPatch(doc, new LayoutPatchOps(Reorder: new[] { "m01" })));

        // Reorder 重复 id
        Assert.Throws<InvalidOperationException>(() =>
            MossLayoutDoc.ApplyPatch(doc, new LayoutPatchOps(Reorder: new[] { "m01", "m01" })));
    }
}
