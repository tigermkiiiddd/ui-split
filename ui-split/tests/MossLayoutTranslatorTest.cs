using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.UiSplit;
using Xunit;

namespace UiSplitServer.Tests;

public class MossLayoutTranslatorTest
{
    static string RepoRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    static MossLayoutPresetCatalog Presets() =>
        MossLayoutPresetCatalog.LoadFromFile(Path.Combine(RepoRoot(), "ui-split", "config", "moss_layout_presets.json"));

    // ─────────────────────────── 与 A/B 锁定字面量逐字节一致 ───────────────────────────

    [Fact]
    public void ToModelJson_SpecSkeleton_ByteIdenticalToLockedLiteral()
    {
        const string expected =
            """{"summary":{"meta":["poster"],"canvas":"single","caption":"This page has exactly 0 panel(s) and exactly 1 text element(s). Render ONLY the text listed below, with the exact wording given. Do NOT invent any additional dialogue, speech bubble, caption, sound effect or lettering, and do not fill empty space with text — any text that is not listed is an error.\n\nA warm cafe poster. A ceramic cup of latte sits on a walnut table ...","palette":["#3E2723","#F5E9DA","#C8A165"]},"items":[{"label":"object","caption":"Full-canvas warm paper background with subtle grain","bbox":[-768,-512,768,512]},{"label":"object","caption":"A bone-white ceramic latte cup ..., standing in front of the glass carafe; its left side occludes the carafe's lower-left body, small contact shadow under the base","bbox":[132,-92,522,348]},{"label":"text","caption":"Large serif headline in deep brown, centered","bbox":[-672,-400,-416,400],"text":"MORNING\nROAST"}],"bbox_coord_space":"abs_centralized","bbox_format":"yxyx"}""";

        var doc = new MossLayoutDoc(
            1024, 1536,
            new MossLayoutSummary(
                Caption: "A warm cafe poster. A ceramic cup of latte sits on a walnut table ...",
                Meta: new[] { "poster" },
                Canvas: "single",
                Palette: new[] { "#3E2723", "#F5E9DA", "#C8A165" }),
            new[]
            {
                new MossLayoutItem("m01", "object", "Full-canvas warm paper background with subtle grain", new LayoutRect(0, 0, 1024, 1536)),
                new MossLayoutItem("m02", "object", "A bone-white ceramic latte cup ..., standing in front of the glass carafe; its left side occludes the carafe's lower-left body, small contact shadow under the base", new LayoutRect(420, 900, 440, 390)),
                new MossLayoutItem("m03", "text", "Large serif headline in deep brown, centered", new LayoutRect(112, 96, 800, 256), Text: "MORNING\nROAST"),
            });

        var actual = MossLayoutTranslator.ToModelJson(doc, Presets());
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ToModelJson_TwoPanelComic_RtlNumbering_ByteIdenticalToLockedLiteral()
    {
        const string expected =
            """{"summary":{"canvas":"multi_panel","caption":"The page is divided into 2 panels. Panels are read RIGHT TO LEFT, top to bottom.\n\nThis page contains NO lettering at all: no speech bubbles, no captions, no sound effects, no text of any kind.\n\nTwo-panel comic page."},"items":[{"label":"object","caption":"PANEL TWO, the full-height panel on the LEFT of the page","bbox":[-512,-512,512,0]},{"label":"object","caption":"PANEL ONE, the full-height panel on the RIGHT of the page","bbox":[-512,0,512,512]}],"bbox_coord_space":"abs_centralized","bbox_format":"yxyx"}""";

        var doc = new MossLayoutDoc(
            1024, 1024,
            new MossLayoutSummary("Two-panel comic page."),
            new[]
            {
                new MossLayoutItem("m01", "object", "", new LayoutRect(0, 0, 512, 1024), Role: "panel"),
                new MossLayoutItem("m02", "object", "", new LayoutRect(512, 0, 512, 1024), Role: "panel"),
            });

        var actual = MossLayoutTranslator.ToModelJson(doc, Presets());
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ToModelJson_NativeBasic_ByteIdenticalToLockedLiteral()
    {
        const string expected =
            """{"summary":{"canvas":"single","caption":"This page contains NO lettering at all: no speech bubbles, no captions, no sound effects, no text of any kind.\n\nA simple game HUD screen."},"items":[{"label":"object","caption":"dark blue gradient panel","bbox":[-64,-64,64,64]},{"label":"object","caption":"rounded pill button with gold border","bbox":[-16,-32,8,32]}],"bbox_coord_space":"abs_centralized","bbox_format":"yxyx"}""";

        var doc = new MossLayoutDoc(
            128, 128,
            new MossLayoutSummary("A simple game HUD screen.", Canvas: "single"),
            new[]
            {
                new MossLayoutItem("m01", "object", "dark blue gradient panel", new LayoutRect(0, 0, 128, 128)),
                new MossLayoutItem("m02", "object", "rounded pill button with gold border", new LayoutRect(32, 48, 64, 24)),
            });

        var actual = MossLayoutTranslator.ToModelJson(doc, Presets());
        Assert.Equal(expected, actual);
    }

    // ─────────────────────────── 严格白名单防泄露 & 固定键序 ───────────────────────────

    [Fact]
    public void ToModelJson_StrictWhitelist_ZeroEditorOrInternalFieldLeakage()
    {
        var doc = new MossLayoutDoc(
            768, 1360,
            new MossLayoutSummary("场景描述", Palette: new[] { "#111111" }),
            new[]
            {
                new MossLayoutItem(
                    Id: "m01",
                    Label: "object",
                    Caption: "city street",
                    Rect: new LayoutRect(16, 16, 736, 644),
                    Tags: Array.Empty<string>(),       // 空数组不得输出
                    Palette: Array.Empty<string>(),    // 空数组不得输出
                    Note: "第一格备注",
                    Role: "panel",
                    Shape: "rect",
                    Frame: "border",
                    Camera: "close"),
                new MossLayoutItem(
                    Id: "m02",
                    Label: "character",
                    Caption: "smiling heroine",
                    Rect: new LayoutRect(100, 100, 200, 400),
                    Tags: new[] { "girl", "heroine" },
                    Palette: new[] { "#FFAA00" },
                    Note: "主角框",
                    Character: "[@主角](#ref:t1)",
                    CharacterTag: "CHARACTER ONE - HEROINE"),
                new MossLayoutItem(
                    Id: "m03",
                    Label: "text",
                    Caption: "bold",
                    Rect: new LayoutRect(400, 100, 200, 120),
                    Text: "敬请期待",
                    Note: "气泡字",
                    Size: 36,
                    Font: "serif",
                    Bubble: "speech"),
            },
            Style: "mono",
            Vertical: false,
            Characters: new[] { "CHARACTER ONE - HEROINE: long dark hair" });

        var compiled = MossLayoutTranslator.ToModelJson(doc, Presets());

        // 单行紧凑、中文直出、不转义 \uXXXX
        Assert.DoesNotContain('\n', compiled);
        Assert.Contains("敬请期待", compiled, StringComparison.Ordinal);
        Assert.Contains("场景描述", compiled, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", compiled, StringComparison.OrdinalIgnoreCase);

        // 编辑器/内部字段 0 泄露（以带冒号的键名校验，避免误伤 "label":"character" 值）
        foreach (var forbidden in new[]
        {
            "\"id\":", "\"rect\":", "\"note\":", "\"size\":", "\"font\":", "\"role\":",
            "\"shape\":", "\"frame\":", "\"camera\":", "\"bubble\":", "\"character\":",
            "\"characterTag\":", "\"style\":", "\"vertical\":", "\"characters\":",
            "\"width\":", "\"height\":", "第一格备注", "主角框", "气泡字", "[@主角](#ref:t1)",
        })
        {
            Assert.DoesNotContain(forbidden, compiled, StringComparison.Ordinal);
        }

        using var parsed = JsonDocument.Parse(compiled);
        var root = parsed.RootElement;

        // 根固定键序
        Assert.Equal(
            new[] { "summary", "items", "bbox_coord_space", "bbox_format" },
            root.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("abs_centralized", root.GetProperty("bbox_coord_space").GetString());
        Assert.Equal("yxyx", root.GetProperty("bbox_format").GetString());

        // summary 固定键序（meta 从 mono 风格继承）
        var summaryEl = root.GetProperty("summary");
        Assert.Equal(
            new[] { "meta", "canvas", "caption", "palette" },
            summaryEl.EnumerateObject().Select(p => p.Name).ToArray());

        // item 严格白名单 6 键与固定键序
        var items = root.GetProperty("items");
        Assert.Equal(new[] { "label", "caption", "bbox" },
            items[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(new[] { "label", "caption", "bbox", "tags", "palette" },
            items[1].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(new[] { "label", "caption", "bbox", "text" },
            items[2].EnumerateObject().Select(p => p.Name).ToArray());

        // 验证词库短语全部展开
        var summaryCaption = summaryEl.GetProperty("caption").GetString()!;
        Assert.StartsWith("High-taste, black and white vertical 2D manga comic", summaryCaption);
        Assert.Contains("The page is divided into 1 panel.", summaryCaption);
        Assert.Contains("exactly 1 panel(s) and exactly 1 text element(s)", summaryCaption);
        Assert.Contains("Dialogue uses white speech bubbles with tails", summaryCaption);
        Assert.EndsWith("<|/character_list|>", summaryCaption);
        Assert.Contains("- CHARACTER ONE - HEROINE: long dark hair", summaryCaption);

        var p0Cap = items[0].GetProperty("caption").GetString()!;
        Assert.Equal(
            "rectangular panel, crisp black panel border, close-up, PANEL ONE, the full-width panel at the TOP of the page, city street",
            p0Cap);

        var charCap = items[1].GetProperty("caption").GetString()!;
        Assert.Equal("CHARACTER ONE - HEROINE, inside PANEL ONE only, smiling heroine", charCap);

        var txtCap = items[2].GetProperty("caption").GetString()!;
        Assert.Equal("white oval speech bubble, thin black outline, serif text, bold, horizontal lettering", txtCap);
    }

    // ─────────────────────────── 坐标重投影精确性 ───────────────────────────

    [Fact]
    public void ToModelJson_TargetRescale_FloorTopLeft_CeilBottomRight_ExactIntegers()
    {
        // 源画布 1000x500 -> 目标画布 500x250（缩放 0.5x）
        // rect (101, 51, 99, 49) => xyxy [101, 51, 200, 100]
        // x1 = floor(101 * 0.5) - 250 = floor(50.5) - 250 = 50 - 250 = -200
        // y1 = floor(51 * 0.5) - 125  = floor(25.5) - 125 = 25 - 125 = -100
        // x2 = ceil(200 * 0.5) - 250  = 100 - 250 = -150
        // y2 = ceil(100 * 0.5) - 125  = 50 - 125 = -75
        // yxyx => [-100, -200, -75, -150]
        var doc = new MossLayoutDoc(
            1000, 500,
            new MossLayoutSummary("scaled"),
            new[] { new MossLayoutItem("m01", "object", "box", new LayoutRect(101, 51, 99, 49)) });

        var compiled = MossLayoutTranslator.ToModelJson(doc, targetW: 500, targetH: 250);
        using var parsed = JsonDocument.Parse(compiled);
        var bbox = parsed.RootElement.GetProperty("items")[0].GetProperty("bbox")
            .EnumerateArray().Select(e => e.GetInt32()).ToArray();
        Assert.Equal(new[] { -100, -200, -75, -150 }, bbox);
    }

    // ─────────────────────────── 词库与几何推导细节 ───────────────────────────

    [Fact]
    public void ToModelJson_BleedShape_SkipsFramePhrase()
    {
        var doc = new MossLayoutDoc(
            768, 1360,
            new MossLayoutSummary("bleed test"),
            new[]
            {
                new MossLayoutItem("m01", "object", "sky", new LayoutRect(0, 0, 768, 600),
                    Shape: "bleed-top", Frame: "border"),
            });

        var compiled = MossLayoutTranslator.ToModelJson(doc, Presets());
        using var parsed = JsonDocument.Parse(compiled);
        var cap = parsed.RootElement.GetProperty("items")[0].GetProperty("caption").GetString()!;
        Assert.Contains("panel bleeding off the top edge, no border", cap);
        Assert.DoesNotContain("crisp black panel border", cap);
    }

    [Fact]
    public void ToModelJson_NonBubbleText_NeverInjectsBubbleRuleOrLettering()
    {
        var doc = new MossLayoutDoc(
            1360, 768,
            new MossLayoutSummary("Game UI loading screen"),
            new[]
            {
                new MossLayoutItem("m01", "text", "bold title", new LayoutRect(400, 40, 560, 120), Text: "ASCENT"),
            },
            Vertical: false);

        var compiled = MossLayoutTranslator.ToModelJson(doc, Presets());
        using var parsed = JsonDocument.Parse(compiled);
        var summaryCap = parsed.RootElement.GetProperty("summary").GetProperty("caption").GetString()!;
        Assert.Contains("exactly 0 panel(s) and exactly 1 text element(s)", summaryCap);
        Assert.DoesNotContain("Dialogue uses white speech bubbles", summaryCap);
        Assert.Equal("bold title", parsed.RootElement.GetProperty("items")[0].GetProperty("caption").GetString());
    }

    [Fact]
    public void ToModelJson_FullPagePanelWithInsets_And_BreakoutPhrases()
    {
        var doc = new MossLayoutDoc(
            896, 1152,
            new MossLayoutSummary("x"),
            new[]
            {
                new MossLayoutItem("m01", "object", "hallway", new LayoutRect(0, 0, 896, 1152), Role: "panel"),
                new MossLayoutItem("m02", "object", "left inset", new LayoutRect(8, 680, 312, 350), Role: "panel"),
                new MossLayoutItem("m03", "object", "centre inset", new LayoutRect(335, 815, 325, 329), Role: "panel"),
            });

        var compiled = MossLayoutTranslator.ToModelJson(doc);
        using var parsed = JsonDocument.Parse(compiled);
        var items = parsed.RootElement.GetProperty("items");
        Assert.Equal("PANEL ONE, the full-page panel filling the entire page, hallway", items[0].GetProperty("caption").GetString());
        Assert.Equal("PANEL TWO, a small inset panel at the BOTTOM of the page, centre inset", items[2].GetProperty("caption").GetString());
        Assert.Equal("PANEL THREE, a small inset panel at the BOTTOM on the LEFT of the page, left inset", items[1].GetProperty("caption").GetString());

        // 破框：上下两格，人物压住下格并伸入上格 ≥10%
        var breakoutDoc = new MossLayoutDoc(
            768, 1360,
            new MossLayoutSummary("x"),
            new[]
            {
                new MossLayoutItem("m01", "object", "top", new LayoutRect(16, 16, 736, 644), Role: "panel"),
                new MossLayoutItem("m02", "object", "bottom", new LayoutRect(16, 700, 736, 644), Role: "panel"),
                new MossLayoutItem("m03", "character", "girl", new LayoutRect(200, 500, 360, 400)),
                new MossLayoutItem("m04", "character", "girl, broken out to the PANEL ONE", new LayoutRect(200, 500, 360, 400)),
                new MossLayoutItem("m05", "object", "PANEL ONE, custom", new LayoutRect(16, 16, 100, 100), Role: "panel"),
            });

        using var bParsed = JsonDocument.Parse(MossLayoutTranslator.ToModelJson(breakoutDoc));
        var bItems = bParsed.RootElement.GetProperty("items");
        Assert.Equal("inside PANEL TWO and broken out to the PANEL ONE, girl", bItems[2].GetProperty("caption").GetString());
        // 作者手写 broken out 不重复加
        Assert.Equal("girl, broken out to the PANEL ONE", bItems[3].GetProperty("caption").GetString());
        // 作者手写 PANEL 开头不覆盖
        Assert.Equal("PANEL ONE, custom", bItems[4].GetProperty("caption").GetString());
    }

    [Fact]
    public void ToModelJson_InvalidCanvasDimensions_Throws()
    {
        var empty = MossLayoutDoc.Empty();
        var ex = Assert.Throws<InvalidOperationException>(() => MossLayoutTranslator.ToModelJson(empty));
        Assert.Contains("画布尺寸无效", ex.Message);
    }
}
