using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SkiaSharp;
using SpritePipeline.Core.UiSplit;
using Xunit;

namespace SpritePipelineCore.Tests;

/// <summary>
/// 文字效果（填充/描边/外发光/投影，纯色或渐变）的像素级回归。
/// 只经 TextRender 纯函数，不经 HTTP 路由；schema 断言 ui_split_text 的声明四层之一（声明）。
/// </summary>
public class TextRenderEffectsTest
{
    static TextRender.PaintSpec Solid(string color) => new() { Type = "solid", Color = color };

    static TextRender.PaintSpec Linear(double angle, params (double Off, string Color)[] stops) => new()
    {
        Type = "linear",
        Angle = angle,
        Stops = stops.Select(s => new TextRender.GradientStop { Offset = s.Off, Color = s.Color }).ToList(),
    };

    static SKBitmap Decode(TextRender.RenderResult r) => SKBitmap.Decode(r.Png)!;

    /// <summary>alpha ≥ 阈值的像素包围盒（像素坐标，右/下为开区间）。</summary>
    static (int Left, int Top, int Right, int Bottom) Box(SKBitmap bmp, Func<SKColor, bool> pred)
    {
        int l = int.MaxValue, t = int.MaxValue, r = -1, b = -1;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                if (!pred(bmp.GetPixel(x, y))) continue;
                l = Math.Min(l, x); t = Math.Min(t, y);
                r = Math.Max(r, x + 1); b = Math.Max(b, y + 1);
            }
        Assert.True(r > 0, "包围盒内没有命中像素");
        return (l, t, r, b);
    }

    static bool Opaque(SKColor c) => c.Alpha >= 200;

    static bool WhiteOpaque(SKColor c) => c.Alpha >= 250 && c.Red >= 250 && c.Green >= 250 && c.Blue >= 250;

    // ─────────── 渐变 ───────────

    [Fact]
    public void LinearGradientFill_TopAndBottomOfGlyphDiffer()
    {
        // 竖向渐变（90°）：红 → 蓝。字形顶部偏红，底部偏蓝。
        var r = TextRender.Render(new TextRender.Request
        {
            Content = "H",
            FontSize = 120,
            Fill = Linear(90, (0, "#FF0000"), (1, "#0000FF")),
        }, null);
        using var bmp = Decode(r);
        var box = Box(bmp, Opaque);
        var band = Math.Max(3, (box.Bottom - box.Top) / 5);

        var top = Average(bmp, box.Top, box.Top + band);
        var bottom = Average(bmp, box.Bottom - band, box.Bottom);
        Assert.True(top.Red > top.Blue + 80, $"顶部应偏红: {top}");
        Assert.True(bottom.Blue > bottom.Red + 80, $"底部应偏蓝: {bottom}");
    }

    static SKColor Average(SKBitmap bmp, int y0, int y1)
    {
        long r = 0, g = 0, b = 0, n = 0;
        for (var y = y0; y < y1; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (!Opaque(c)) continue;
                r += c.Red; g += c.Green; b += c.Blue; n++;
            }
        Assert.True(n > 0, "取样带内没有不透明像素");
        return new SKColor((byte)(r / n), (byte)(g / n), (byte)(b / n));
    }

    // ─────────── 投影 ───────────

    [Fact]
    public void Shadow_LandsAtOffset_AndBitmapGrowsByMargin()
    {
        // 填充全透明，只看投影：投影包围盒相对「无偏移投影」整体右移 dx、下移 dy，并且外扩 Margin 把位图撑大。
        const int dx = 20, dy = 6;
        var shifted = TextRender.Render(new TextRender.Request
        {
            Content = "I",
            FontSize = 80,
            Fill = Solid("#FFFFFF00"),
            Shadow = new TextRender.ShadowSpec { Color = "#000000", OffsetX = dx, OffsetY = dy, Blur = 0, Opacity = 1 },
        }, null);
        var flat = TextRender.Render(new TextRender.Request
        {
            Content = "I",
            FontSize = 80,
            Fill = Solid("#FFFFFF00"),
            Shadow = new TextRender.ShadowSpec { Color = "#000000", OffsetX = 0, OffsetY = 0, Blur = 0, Opacity = 1 },
        }, null);

        Assert.Equal(20, shifted.Margin);  // max(|dx|,|dy|) 与模糊 0
        Assert.Equal(0, flat.Margin);
        Assert.True(shifted.Width > flat.Width);

        using var a = Decode(shifted);
        using var b = Decode(flat);
        var boxA = Box(a, Opaque);
        var boxB = Box(b, Opaque);
        // 位图外扩 Margin 后本体平移 Margin，投影再叠 dx/dy
        Assert.Equal(shifted.Margin + dx, boxA.Left - boxB.Left);
        Assert.Equal(shifted.Margin + dy, boxA.Top - boxB.Top);
    }

    // ─────────── 外发光 ───────────

    [Fact]
    public void Glow_HasSemiTransparentRedPixelsOutsideGlyph()
    {
        var r = TextRender.Render(new TextRender.Request
        {
            Content = "I",
            FontSize = 80,
            Fill = Solid("#FFFFFF"),
            Glow = new TextRender.GlowSpec { Color = "#FF0000", Size = 12, Opacity = 1 },
        }, null);
        Assert.Equal(18, r.Margin); // 大小 12 → 3σ 覆盖 1.5 × 12
        using var bmp = Decode(r);

        // 发光的半透明红像素：只可能来自发光（白色字的抗锯齿边缘是白的，不是红的）。
        var glowPixels = 0;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Alpha >= 20 && c.Alpha <= 235 && c.Red > c.Green + 100) glowPixels++;
            }
        Assert.True(glowPixels > 0, "应有半透明红色发光像素");
    }

    [Fact]
    public void Glow_DoesNotMoveTextBody()
    {
        var plain = TextRender.Render(new TextRender.Request { Content = "I", FontSize = 80, Fill = Solid("#FFFFFF") }, null);
        var glow = TextRender.Render(new TextRender.Request
        {
            Content = "I",
            FontSize = 80,
            Fill = Solid("#FFFFFF"),
            Glow = new TextRender.GlowSpec { Color = "#FF0000", Size = 12, Opacity = 1 },
        }, null);

        using var a = Decode(plain);
        using var b = Decode(glow);
        var bodyA = Box(a, WhiteOpaque);
        var bodyB = Box(b, WhiteOpaque);
        // 位图外扩 Margin：本体在新位图里多退 Margin 圈，但相对锚点不动
        Assert.Equal(bodyA.Left + glow.Margin, bodyB.Left);
        Assert.Equal(bodyA.Top + glow.Margin, bodyB.Top);
        Assert.Equal(bodyA.Right - bodyA.Left, bodyB.Right - bodyB.Left);
        Assert.Equal(bodyA.Bottom - bodyA.Top, bodyB.Bottom - bodyB.Top);
    }

    // ─────────── 描边 ───────────

    [Fact]
    public void Stroke_ExpandsMarginByWidth_AndKeepsBodyPosition()
    {
        var plain = TextRender.Render(new TextRender.Request { Content = "I", FontSize = 80, Fill = Solid("#FFFFFF") }, null);
        var stroked = TextRender.Render(new TextRender.Request
        {
            Content = "I",
            FontSize = 80,
            Fill = Solid("#FFFFFF"),
            Stroke = new TextRender.StrokeSpec { Width = 6, Fill = Solid("#000000") },
        }, null);
        Assert.Equal(6, stroked.Margin);
        using var a = Decode(plain);
        using var b = Decode(stroked);
        var bodyA = Box(a, WhiteOpaque);
        var bodyB = Box(b, WhiteOpaque);
        Assert.Equal(bodyA.Left + 6, bodyB.Left);
        Assert.Equal(bodyA.Top + 6, bodyB.Top);
    }

    // ─────────── 非法参数：如实报错 ───────────

    [Fact]
    public void InvalidEffectParams_AreReportedNotSilentlyDropped()
    {
        Assert.Throws<InvalidOperationException>(() => TextRender.Render(new TextRender.Request
        {
            Content = "x",
            Fill = new TextRender.PaintSpec { Type = "radial", Color = "#FFFFFF" },
        }, null));

        Assert.Throws<InvalidOperationException>(() => TextRender.Render(new TextRender.Request
        {
            Content = "x",
            Fill = Linear(90, (0, "#FFFFFF")), // 单段渐变
        }, null));

        Assert.Throws<InvalidOperationException>(() => TextRender.Render(new TextRender.Request
        {
            Content = "x",
            Fill = Linear(90, (0.8, "#FFFFFF"), (0.2, "#000000")), // 位置非递增
        }, null));

        Assert.Throws<InvalidOperationException>(() => TextRender.Render(new TextRender.Request
        {
            Content = "x",
            Stroke = new TextRender.StrokeSpec { Width = -1 },
        }, null));

        Assert.Throws<InvalidOperationException>(() => TextRender.Render(new TextRender.Request
        {
            Content = "x",
            Glow = new TextRender.GlowSpec { Color = "#FFFFFF", Size = 8, Opacity = 1.5 },
        }, null));

        Assert.Throws<InvalidOperationException>(() => TextRender.Render(new TextRender.Request
        {
            Content = "x",
            Shadow = new TextRender.ShadowSpec { Color = "not-a-color", OffsetX = 2, OffsetY = 2, Blur = 1, Opacity = 1 },
        }, null));

        Assert.Throws<InvalidOperationException>(() => TextRender.Render(new TextRender.Request
        {
            Content = "x",
            Shadow = new TextRender.ShadowSpec { Color = "#000000", OffsetX = 2, OffsetY = 2, Blur = -3, Opacity = 1 },
        }, null));
    }

    // ─────────── 字体清单：单一实现 TextRender.ListFonts（HTTP 与 agent 共用） ───────────

    [Fact]
    public void ListFonts_ReturnsSystemFonts_AndProjectUploadsByName()
    {
        var root = Path.Combine(Path.GetTempPath(), "fontlist-" + Guid.NewGuid().ToString("N"));
        var fonts = Path.Combine(root, "assets", "fonts");
        Directory.CreateDirectory(fonts);
        try
        {
            File.WriteAllBytes(Path.Combine(fonts, "MyBrand.ttf"), new byte[] { 0 });
            File.WriteAllBytes(Path.Combine(fonts, "notes.txt"), new byte[] { 0 }); // 非字体扩展名不列

            var withProject = TextRender.ListFonts(root);
            Assert.Equal(new[] { "MyBrand" }, withProject.UserFonts);
            Assert.Equal(TextRender.ListFonts(null).SystemFonts, withProject.SystemFonts);

            var noProject = TextRender.ListFonts(null);
            Assert.Empty(noProject.UserFonts);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ─────────── 声明层说明 ───────────
    // 老仓库在这里断言 AgentToolSchema 的 ui_split_text/ui_split_fonts 工具 schema（声明四层之一）。
    // ui-split 无内置 agent，声明层改为 /api/ui-split/text 与 /api/fonts 路由的请求校验——
    // 该断言由集成阶段的路由测试接替（ui_split_text 路由拒绝旧扁平颜色字段、效果四槽位齐全）。
}
