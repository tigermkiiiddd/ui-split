using System;
using System.Collections.Generic;
using System.Linq;
using SkiaSharp;
using SpritePipeline.Core.UiSplit;
using Xunit;

namespace SpritePipelineCore.Tests;

/// <summary>
/// 透明通道泛洪切分（线路二「整体提取 → 按连通域分离独立组件」的承载）。
/// 判据核心是一条分档逻辑：**彼此分开的元素能切开，叠在一起的切不开**——
/// 后者本来就该走「从顶往下逐个解离」，不是这里的误切。
/// </summary>
public class AlphaComponentsTest
{
    static SKBitmap Transparent(int w, int h)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        return bmp;
    }

    static byte[] Encode(SKBitmap bmp)
    {
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    static void Fill(SKBitmap bmp, int x, int y, int w, int h, SKColor color)
    {
        for (var yy = y; yy < y + h; yy++)
            for (var xx = x; xx < x + w; xx++)
                bmp.SetPixel(xx, yy, color);
    }

    /// <summary>三块互不相连的元素 → 切成三个，矩形与面积对得上，编号先上后下、同高从左到右。</summary>
    [Fact]
    public void Split_SeparateElements_YieldsOneComponentEach()
    {
        using var sheet = Transparent(200, 100);
        Fill(sheet, 10, 10, 20, 20, SKColors.Red);    // 左上：20x20=400
        Fill(sheet, 100, 10, 30, 15, SKColors.Green); // 右上：30x15=450，与左上同高、x 更大
        Fill(sheet, 50, 60, 10, 10, SKColors.Blue);   // 下方：10x10=100

        var components = AlphaComponents.Split(Encode(sheet));

        Assert.Equal(3, components.Count);
        // 先上后下：第 1、2 个 y=10，按 x 排；第 3 个 y=60。
        Assert.Equal(new BboxMask.Box(10, 10, 20, 20), components[0].Bounds);
        Assert.Equal(new BboxMask.Box(100, 10, 30, 15), components[1].Bounds);
        Assert.Equal(new BboxMask.Box(50, 60, 10, 10), components[2].Bounds);
        Assert.Equal(1, components[0].Index);
        Assert.Equal(3, components[2].Index);
        Assert.Equal(400, components[0].Area);
        Assert.Equal(450, components[1].Area);
        Assert.NotEmpty(components[0].Png);

        // 切出来的 PNG 尺寸 = 该元素的矩形尺寸。
        using var piece = SKBitmap.Decode(components[0].Png);
        Assert.Equal(20, piece.Width);
        Assert.Equal(20, piece.Height);
    }

    /// <summary>
    /// 叠在一起的（背景框里装着 icon，两者相连）→ 只切出一块。
    /// 这正是 skill 里要 agent 自己判的「需要解离」的那档：泛洪给不了分离，
    /// 代码不假装能切开，agent 看到这一块就得改走逐个解离。
    /// </summary>
    [Fact]
    public void Split_OverlappingElements_StayAsOneComponent()
    {
        using var sheet = Transparent(200, 200);
        // 背景框：40,40 起 120x120 的边框（画成实心方块代表相连的图形）。
        Fill(sheet, 40, 40, 120, 120, SKColors.DarkSlateGray);
        // 框里靠在一起的 icon（贴着框内边，连成一片）。
        Fill(sheet, 60, 60, 30, 30, SKColors.Gold);

        var components = AlphaComponents.Split(Encode(sheet));

        Assert.Single(components);
        Assert.Equal(new BboxMask.Box(40, 40, 120, 120), components[0].Bounds);
    }

    /// <summary>贴着但斜向相接（8 连通才连得上）：算一块。4 连通会误切成碎片。</summary>
    [Fact]
    public void Split_DiagonallyTouching_IsOneComponent()
    {
        using var sheet = Transparent(40, 40);
        Fill(sheet, 5, 5, 10, 10, SKColors.Red); // 覆盖 5..14
        // 从 (15,15) 起——正好与上一块右下角 (14,14) 斜向相邻（8 连通连得上，4 连通连不上）。
        Fill(sheet, 15, 15, 10, 10, SKColors.Red);

        Assert.Single(AlphaComponents.Split(Encode(sheet)));
    }

    /// <summary>噪点（小于 MinArea）丢掉，不产出无意义的碎屑元素。</summary>
    [Fact]
    public void Split_TinySpecks_AreDropped()
    {
        using var sheet = Transparent(100, 100);
        Fill(sheet, 10, 10, 20, 20, SKColors.Red);
        sheet.SetPixel(80, 80, SKColors.White); // 单个像素噪点

        var components = AlphaComponents.Split(Encode(sheet), new AlphaComponents.Options { MinArea = 4 });
        Assert.Single(components);
        Assert.Equal(new BboxMask.Box(10, 10, 20, 20), components[0].Bounds);
    }

    /// <summary>
    /// alphaThreshold 只影响「算不算存在」的判定：低 alpha 像素不计入连通域。
    /// **它不是光晕分离器**——光晕是从本体边缘连续衰减的渐变，任何阈值都会两头不讨好
    /// （调低→整圈光晕仍在框里；调高→本体抗锯齿边与半透明部分一起被吃掉）。
    /// 光晕的排除是提取时提示词 + bbox 避开 + agent 看图验收，代码不参与。
    /// </summary>
    [Fact]
    public void Split_AlphaThreshold_OnlyDecidesPresence()
    {
        using var sheet = Transparent(100, 100);
        // 一块 alpha=3 的极淡像素（解码噪声级），一块正常主体。
        Fill(sheet, 5, 5, 40, 40, new SKColor(255, 0, 0, 3));
        Fill(sheet, 60, 60, 20, 20, new SKColor(255, 0, 0, 255));

        var components = AlphaComponents.Split(Encode(sheet), new AlphaComponents.Options { AlphaThreshold = 8 });
        Assert.Single(components);
        Assert.Equal(new BboxMask.Box(60, 60, 20, 20), components[0].Bounds);
    }

    /// <summary>全透明 = 什么都没提到：返回空，不是造一个空元素。</summary>
    [Fact]
    public void Split_FullyTransparent_ReturnsEmpty()
    {
        using var sheet = Transparent(50, 50);
        Assert.Empty(AlphaComponents.Split(Encode(sheet)));
    }

    /// <summary>Padding 只给 PNG 加透明边，不改变 Bounds（Bounds 是回画布定位用的真值）。</summary>
    [Fact]
    public void Split_Padding_EnlargesPngButNotBounds()
    {
        using var sheet = Transparent(100, 100);
        Fill(sheet, 20, 20, 10, 10, SKColors.Red);

        var c = AlphaComponents.Split(Encode(sheet), new AlphaComponents.Options { Padding = 4 }).Single();
        Assert.Equal(new BboxMask.Box(20, 20, 10, 10), c.Bounds);
        using var piece = SKBitmap.Decode(c.Png);
        Assert.Equal(18, piece.Width);
        Assert.Equal(18, piece.Height);
        // 补的边是透明的，中心是原像素。
        Assert.Equal(0, piece.GetPixel(0, 0).Alpha);
        Assert.Equal(255, piece.GetPixel(9, 9).Alpha);
    }

    [Fact]
    public void Split_InvalidBytes_Throws()
    {
        Assert.ThrowsAny<Exception>(() => AlphaComponents.Split(new byte[] { 1, 2, 3 }));
    }
}
