using System;
using System.Runtime.InteropServices;
using SkiaSharp;
using SpritePipeline.Core.Media;
using Xunit;

namespace SpritePipelineCore.Tests;

/// <summary>
/// 透明图清理回归（去不可见雾 + 修白边）。
/// 去雾：背景雾、与主体断开的淡斑点清零；与主体相连的半透明保留（主体外 3px 内）；实心断块保留；无主体的柔光图层整张不动。
/// 修白边：白色半透明边缘重着色为物体边缘色（勾线黑 / 物体本色），只改 RGB 不改 alpha；
/// 外侧还有可见颜色、离透明区超过 2 层的白色不动。
/// 编码口径：直通 alpha 解码；不透明图 / 无改动原样返回，有改动重编码为 png。
/// </summary>
public class TransparentCleanupTest
{
    // ───── 去雾 ─────

    [Fact]
    public void ClearHaze_ClearsBackgroundFogAroundSolidBody()
    {
        const int w = 30, h = 30;
        var px = NewImage(w, h);
        Fill(px, w, 0, 0, w - 1, h - 1, 50, 50, 50, 1);            // 整张背景 alpha 1 的雾
        Fill(px, w, 5, 5, 14, 14, 200, 100, 50, 255);              // 10x10 实心主体

        var cleared = TransparentCleanup.ClearHaze(px, w, h, out var bodyFound);

        Assert.True(bodyFound);
        Assert.Equal(900 - 100, cleared);
        Assert.Equal(0, AlphaAt(px, w, 0, 0));
        Assert.Equal((0, 0, 0), RgbAt(px, w, 0, 0));
        Assert.Equal(255, AlphaAt(px, w, 5, 5));
        Assert.Equal((200, 100, 50), RgbAt(px, w, 5, 5));
    }

    [Fact]
    public void ClearHaze_ClearsDetachedFaintBlob()
    {
        const int w = 30, h = 30;
        var px = NewImage(w, h);
        Fill(px, w, 5, 5, 14, 14, 200, 100, 50, 255);              // 主体
        Fill(px, w, 22, 22, 24, 24, 90, 90, 90, 60);               // 断开的 3x3 淡斑点（alpha 60，无实心）

        var cleared = TransparentCleanup.ClearHaze(px, w, h, out var bodyFound);

        Assert.True(bodyFound);
        Assert.Equal(9, cleared);
        Assert.Equal(0, AlphaAt(px, w, 23, 23));
        Assert.Equal((0, 0, 0), RgbAt(px, w, 23, 23));
    }

    [Fact]
    public void ClearHaze_KeepsDetachedSolidBlob()
    {
        const int w = 30, h = 30;
        var px = NewImage(w, h);
        Fill(px, w, 5, 5, 14, 14, 200, 100, 50, 255);              // 主体
        Fill(px, w, 22, 22, 23, 23, 120, 120, 120, 200);           // 断开但实心（alpha 200）的小块

        var cleared = TransparentCleanup.ClearHaze(px, w, h, out var bodyFound);

        Assert.True(bodyFound);
        Assert.Equal(0, cleared);
        Assert.Equal(200, AlphaAt(px, w, 22, 22));
    }

    [Fact]
    public void ClearHaze_KeepsFaintPixelWithin3PxOfBody_ClearsBeyond()
    {
        const int w = 30, h = 30;
        var px = NewImage(w, h);
        Fill(px, w, 5, 5, 14, 14, 200, 100, 50, 255);              // 主体右边缘 x=14
        Put(px, w, 16, 10, 10, 200, 30, 3);                        // 距主体 Manhattan 2：保留
        Put(px, w, 20, 10, 10, 200, 30, 3);                        // 距主体 Manhattan 6：清零

        TransparentCleanup.ClearHaze(px, w, h, out _);

        Assert.Equal(3, AlphaAt(px, w, 16, 10));
        Assert.Equal(0, AlphaAt(px, w, 20, 10));
        Assert.Equal((0, 0, 0), RgbAt(px, w, 20, 10));
    }

    [Fact]
    public void ClearHaze_NoBody_OnlyClearsAlphaAtOrBelow2()
    {
        const int w = 12, h = 12;
        var px = NewImage(w, h);
        Fill(px, w, 2, 2, 9, 9, 150, 150, 150, 90);                // 只有柔光（最大 alpha 90，无实心）
        Put(px, w, 0, 0, 255, 255, 255, 2);                        // alpha ≤ 2：清零
        Put(px, w, 11, 11, 255, 255, 255, 1);                      // alpha ≤ 2：清零

        var cleared = TransparentCleanup.ClearHaze(px, w, h, out var bodyFound);

        Assert.False(bodyFound);
        Assert.Equal(2, cleared);
        Assert.Equal(90, AlphaAt(px, w, 5, 5));
        Assert.Equal(0, AlphaAt(px, w, 0, 0));
        Assert.Equal(0, AlphaAt(px, w, 11, 11));
    }

    // ───── 修白边 ─────

    [Fact]
    public void RepairFringe_BlackOutlined_WhiteRingBecomesBlack()
    {
        const int w = 16, h = 16;
        var px = NewImage(w, h);
        Fill(px, w, 4, 4, 9, 9, 0, 0, 0, 255);                     // 1px 黑色实心勾线（外框）
        Fill(px, w, 5, 5, 8, 8, 200, 30, 30, 255);                 // 内部红色实心
        for (var y = 3; y <= 10; y++)
            for (var x = 3; x <= 10; x++)
                if (x < 4 || x > 9 || y < 4 || y > 9)
                    Put(px, w, x, y, 230, 230, 230, 120);          // 勾线外侧一圈半透明白

        var repaired = TransparentCleanup.RepairFringe(px, w, h);

        Assert.Equal(28, repaired);                                 // 8x8 外框 - 6x6 内框 = 28 个白边像素
        for (var y = 3; y <= 10; y++)
        {
            for (var x = 3; x <= 10; x++)
            {
                if (x >= 4 && x <= 9 && y >= 4 && y <= 9) continue;
                Assert.Equal((0, 0, 0), RgbAt(px, w, x, y));
                Assert.Equal(120, AlphaAt(px, w, x, y));
            }
        }
        Assert.Equal((0, 0, 0), RgbAt(px, w, 4, 4));
        Assert.Equal(255, AlphaAt(px, w, 4, 4));
        Assert.Equal((200, 30, 30), RgbAt(px, w, 6, 6));
    }

    [Fact]
    public void RepairFringe_NoOutline_WhiteRingTakesObjectColor()
    {
        const int w = 16, h = 16;
        var px = NewImage(w, h);
        Fill(px, w, 4, 4, 9, 9, 200, 30, 30, 255);                 // 红色实心方块，无勾线
        for (var y = 3; y <= 10; y++)
            for (var x = 3; x <= 10; x++)
                if (x < 4 || x > 9 || y < 4 || y > 9)
                    Put(px, w, x, y, 230, 230, 230, 120);          // 外圈半透明白

        TransparentCleanup.RepairFringe(px, w, h);

        Assert.Equal((200, 30, 30), RgbAt(px, w, 3, 3));
        Assert.Equal((200, 30, 30), RgbAt(px, w, 10, 6));
        Assert.Equal(120, AlphaAt(px, w, 3, 3));
    }

    [Fact]
    public void RepairFringe_BlockedByVisibleNonWhiteNeighbour_Unchanged()
    {
        const int w = 12, h = 5;
        var px = NewImage(w, h);
        Put(px, w, 3, 2, 200, 30, 30, 60);                         // Q：外侧可见的非白颜色（alpha 60）
        Put(px, w, 4, 2, 230, 230, 230, 120);                      // P：白色半透明，外侧还有 Q，应被阻挡
        Fill(px, w, 5, 2, 10, 2, 200, 30, 30, 255);                // 红色实心

        var repaired = TransparentCleanup.RepairFringe(px, w, h);

        Assert.Equal(0, repaired);
        Assert.Equal((230, 230, 230), RgbAt(px, w, 4, 2));
        Assert.Equal(120, AlphaAt(px, w, 4, 2));
    }

    [Fact]
    public void RepairFringe_HighlightFarFromEdge_Unchanged()
    {
        const int w = 15, h = 15;
        var px = NewImage(w, h);
        Fill(px, w, 2, 2, 12, 12, 200, 30, 30, 255);               // 红色实心，四周 2px 透明
        Put(px, w, 7, 7, 230, 230, 230, 120);                      // 中心的白色半透明高光，距透明区 5 层

        var repaired = TransparentCleanup.RepairFringe(px, w, h);

        Assert.Equal(0, repaired);
        Assert.Equal((230, 230, 230), RgbAt(px, w, 7, 7));
        Assert.Equal(120, AlphaAt(px, w, 7, 7));
    }

    // ───── 编码图入口 ─────

    [Fact]
    public void ProcessEncoded_OpaquePng_ReturnedUnchanged()
    {
        const int w = 16, h = 16;
        var px = NewImage(w, h);
        Fill(px, w, 0, 0, w - 1, h - 1, 90, 140, 200, 255);
        var bytes = EncodeImage(px, w, h, SKEncodedImageFormat.Png, 100);

        var result = TransparentCleanup.ProcessEncoded(bytes, "png");

        Assert.False(result.Changed);
        Assert.Same(bytes, result.Bytes);
        Assert.Equal("png", result.Ext);
    }

    [Fact]
    public void ProcessEncoded_Jpeg_ReturnedUnchanged()
    {
        const int w = 16, h = 16;
        var px = NewImage(w, h);
        Fill(px, w, 0, 0, w - 1, h - 1, 90, 140, 200, 255);
        var bytes = EncodeImage(px, w, h, SKEncodedImageFormat.Jpeg, 95);

        var result = TransparentCleanup.ProcessEncoded(bytes, "jpg");

        Assert.False(result.Changed);
        Assert.Same(bytes, result.Bytes);
        Assert.Equal("jpg", result.Ext);
    }

    [Fact]
    public void ProcessEncoded_PngWithHaze_ReencodedAsPng()
    {
        const int w = 20, h = 20;
        var px = NewImage(w, h);
        Fill(px, w, 0, 0, w - 1, h - 1, 50, 50, 50, 1);            // 背景雾
        Fill(px, w, 3, 3, 12, 12, 200, 100, 50, 255);              // 主体
        var bytes = EncodeImage(px, w, h, SKEncodedImageFormat.Png, 100);

        var result = TransparentCleanup.ProcessEncoded(bytes, "png");

        Assert.True(result.Changed);
        Assert.Equal("png", result.Ext);
        Assert.Equal(400 - 100, result.Stats!.HazeClearedPx);
        var back = DecodeRgba(result.Bytes, w, h);
        Assert.Equal(0, AlphaAt(back, w, 0, 0));
        Assert.Equal(255, AlphaAt(back, w, 3, 3));
        Assert.Equal((200, 100, 50), RgbAt(back, w, 3, 3));
    }

    [Fact]
    public void ProcessEncoded_WebpWithAlphaThatChanges_ReturnsPng()
    {
        // 用 alpha 60 的断开淡斑点作为触发清理的信号：有损 webp 对 alpha 1 之类的极低值会量化，但 60 足够稳定。
        const int w = 20, h = 20;
        var px = NewImage(w, h);
        Fill(px, w, 3, 3, 12, 12, 200, 100, 50, 255);
        Fill(px, w, 15, 15, 17, 17, 90, 90, 90, 60);
        var bytes = EncodeImage(px, w, h, SKEncodedImageFormat.Webp, 100);

        var result = TransparentCleanup.ProcessEncoded(bytes, "webp");

        Assert.True(result.Changed);
        Assert.Equal("png", result.Ext);
    }

    [Fact]
    public void ProcessEncoded_PreservesStraightAlphaRgb()
    {
        // 直通 alpha 口径：低 alpha 像素的 RGB 经解码、重编码后必须逐字节保留（预乘会把它毁掉）。
        const int w = 16, h = 16;
        var px = NewImage(w, h);
        Fill(px, w, 0, 0, w - 1, h - 1, 0, 0, 0, 1);               // 背景雾，触发一次重编码
        Fill(px, w, 2, 2, 13, 13, 120, 120, 120, 255);             // 主体
        Put(px, w, 7, 7, 10, 200, 30, 40);                         // 主体内部的低 alpha 彩色像素，两道都不碰
        var bytes = EncodeImage(px, w, h, SKEncodedImageFormat.Png, 100);

        var result = TransparentCleanup.ProcessEncoded(bytes, "png");

        Assert.True(result.Changed);
        var back = DecodeRgba(result.Bytes, w, h);
        Assert.Equal(40, AlphaAt(back, w, 7, 7));
        Assert.Equal((10, 200, 30), RgbAt(back, w, 7, 7));
    }

    // ───── 测试工具 ─────

    static byte[] NewImage(int w, int h) => new byte[w * h * 4];

    static void Put(byte[] px, int w, int x, int y, byte r, byte g, byte b, byte a)
    {
        var o = (y * w + x) * 4;
        px[o] = r;
        px[o + 1] = g;
        px[o + 2] = b;
        px[o + 3] = a;
    }

    static void Fill(byte[] px, int w, int x0, int y0, int x1, int y1, byte r, byte g, byte b, byte a)
    {
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
                Put(px, w, x, y, r, g, b, a);
    }

    static int AlphaAt(byte[] px, int w, int x, int y) => px[(y * w + x) * 4 + 3];

    static (int R, int G, int B) RgbAt(byte[] px, int w, int x, int y)
    {
        var o = (y * w + x) * 4;
        return (px[o], px[o + 1], px[o + 2]);
    }

    /// <summary>直通 RGBA 编码成指定格式（测试输入用）。</summary>
    static byte[] EncodeImage(byte[] rgba, int w, int h, SKEncodedImageFormat format, int quality)
    {
        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Marshal.Copy(rgba, 0, bmp.GetPixels(), rgba.Length);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    /// <summary>按直通 alpha 解码（与生产路径同口径），用于校验输出字节。</summary>
    static byte[] DecodeRgba(byte[] bytes, int w, int h)
    {
        using var stream = new SKMemoryStream(bytes);
        using var codec = SKCodec.Create(stream);
        using var bmp = SKBitmap.Decode(codec, new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var rgba = new byte[w * h * 4];
        var rowBytes = bmp.RowBytes;
        for (var y = 0; y < h; y++)
            Marshal.Copy(IntPtr.Add(bmp.GetPixels(), y * rowBytes), rgba, y * w * 4, w * 4);
        return rgba;
    }
}
