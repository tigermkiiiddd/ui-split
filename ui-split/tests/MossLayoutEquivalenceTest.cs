using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using SpritePipeline.Core.Agent;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Tasks;
using SpritePipeline.Core.UiSplit;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// ui-split 结构化 MOSS 版面（<see cref="MossLayoutDoc"/>）与词库、落库回读、单点翻译（<see cref="MossLayoutTranslator"/>）回归锁：
/// 1) 词库源码与词库 JSON 与主产品副本逐字节一致；
/// 2) 落库 screens.layout_json 为规范化 <see cref="MossLayoutDoc"/>（自动补齐稳定 id、rect:{x,y,w,h}），GET /api/screen 原样回读；
/// 3) Generate 向 Provider 传递强类型 <see cref="ImageTaskRequest.Layout"/>（不再把草稿 JSON 塞进 Prompt）；
/// 4) 经 <see cref="MossLayoutTranslator.ToModelJson"/> 翻译后的模型口径严格白名单 6 键，0 内部字段泄露。
/// </summary>
[Collection("ui-split-editor-serial")]
public class MossLayoutEquivalenceTest
{
    // ─────────────────────────── 词库：与主产品字节级一致 ───────────────────────────

    static string RepoRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    static MossLayoutPresetCatalog Presets() =>
        MossLayoutPresetCatalog.LoadFromFile(Path.Combine(RepoRoot(), "ui-split", "config", "moss_layout_presets.json"));

    [Fact]
    public void PresetCatalogSource_ByteIdentical_ToMainProduct()
    {
        var main = File.ReadAllBytes(Path.Combine(RepoRoot(), "addons", "sprite_pipeline", "Core", "Config", "MossLayoutPresetCatalog.cs"));
        var ui = File.ReadAllBytes(Path.Combine(RepoRoot(), "ui-split", "server", "Core", "Config", "MossLayoutPresetCatalog.cs"));
        Assert.Equal(main, ui);
    }

    [Fact]
    public void PresetJson_ByteIdentical_ToMainProduct()
    {
        var main = File.ReadAllBytes(Path.Combine(RepoRoot(), "config", "moss_layout_presets.json"));
        var ui = File.ReadAllBytes(Path.Combine(RepoRoot(), "ui-split", "config", "moss_layout_presets.json"));
        Assert.Equal(main, ui);
    }

    // ─────────────────────────── 结构化 MossLayoutDoc 落库、回读与提交 ───────────────────────────

    const string StructuredBasic =
        """{"width":128,"height":128,"summary":{"caption":"A simple game HUD screen.","canvas":"single"},"items":[{"id":"m01","label":"object","caption":"dark blue gradient panel","rect":{"x":0,"y":0,"w":128,"h":128}},{"id":"m02","label":"object","caption":"rounded pill button with gold border","rect":{"x":32,"y":48,"w":64,"h":24}}]}""";

    const string StructuredBasicCompiled =
        """{"summary":{"canvas":"single","caption":"This page contains NO lettering at all: no speech bubbles, no captions, no sound effects, no text of any kind.\n\nA simple game HUD screen."},"items":[{"label":"object","caption":"dark blue gradient panel","bbox":[-64,-64,64,64]},{"label":"object","caption":"rounded pill button with gold border","bbox":[-16,-32,8,32]}],"bbox_coord_space":"abs_centralized","bbox_format":"yxyx"}""";

    static string Wrap(string layoutJson) => "{\"layout\":" + layoutJson + "}";

    static string RejectedError(string res)
    {
        using var doc = JsonDocument.Parse(res);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean(), res);
        return doc.RootElement.GetProperty("error").GetString()!;
    }

    [Fact]
    public async Task Structured_StoredAndGetScreen_RoundTripNormalizedDoc()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = Setup(dir);
            var res = await WriteLayoutRaw(app, screenId, Wrap(StructuredBasic));
            Assert.Contains("\"ok\":true", res);

            var stored = app.Db.GetScreen(screenId)!.LayoutJson!;
            var doc = ScreenLayout.Read(stored);
            Assert.Equal(128, doc.Width);
            Assert.Equal(128, doc.Height);
            Assert.Equal(2, doc.Items.Count);
            Assert.Equal(new LayoutRect(0, 0, 128, 128), doc.Items[0].Rect);
            Assert.Equal(new LayoutRect(32, 48, 64, 24), doc.Items[1].Rect);

            var getRes = await Send(app.Router, "GET", "/api/screen", $"screenId={screenId}", null);
            Assert.Equal(200, getRes.Status);
            using var getDoc = JsonDocument.Parse(getRes.BodyText!);
            Assert.Equal(stored, getDoc.RootElement.GetProperty("screen").GetProperty("layoutJson").GetString());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Structured_InputWithoutId_AutoAssignsStableIds_AndTranslatorStripsThem()
    {
        const string inputWithoutIds =
            """{"width":128,"height":128,"summary":{"caption":"A simple game HUD screen.","canvas":"single"},"items":[{"label":"object","caption":"dark blue gradient panel","rect":{"x":0,"y":0,"w":128,"h":128}},{"label":"object","caption":"rounded pill button with gold border","rect":{"x":32,"y":48,"w":64,"h":24}}]}""";
        var dir = TempDir();
        try
        {
            var (app, screenId) = Setup(dir);
            var res = await WriteLayoutRaw(app, screenId, Wrap(inputWithoutIds));
            Assert.Contains("\"ok\":true", res);

            var storedDoc = ScreenLayout.Read(app.Db.GetScreen(screenId)!.LayoutJson);
            Assert.Equal(new[] { "m01", "m02" }, storedDoc.Items.Select(i => i.Id).ToArray());

            var translated = MossLayoutTranslator.ToModelJson(storedDoc, Presets(), 128, 128);
            Assert.Equal(StructuredBasicCompiled, translated);
            Assert.DoesNotContain("\"id\":", translated);
            Assert.DoesNotContain("\"rect\":", translated);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Structured_Generate_PassesTypedLayout_NotDraftJsonInPrompt()
    {
        var dir = TempDir();
        var saved = (TaskRegistry.VideoPollInterval, TaskRegistry.VideoPollIntervalMax, TaskRegistry.LocalPollInterval);
        TaskRegistry.VideoPollInterval = TimeSpan.FromMilliseconds(1);
        TaskRegistry.VideoPollIntervalMax = TimeSpan.FromMilliseconds(1);
        TaskRegistry.LocalPollInterval = TimeSpan.FromMilliseconds(1);
        try
        {
            var (app, screenId) = Setup(dir);
            var stub = RegisterCaptureProvider(app);
            await WriteLayoutRaw(app, screenId, Wrap(StructuredBasic));
            var taskId = await SubmitGenerate(app, screenId);
            var task = await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
            Assert.Equal("done", task!.Record?.Status);

            Assert.NotNull(stub.Layout);
            Assert.Equal(128, stub.Layout!.Width);
            Assert.Equal(2, stub.Layout.Items.Count);
            Assert.Equal("A simple game HUD screen.", stub.Prompt);
            Assert.DoesNotContain("\"items\":", stub.Prompt ?? "");
            Assert.Equal(StructuredBasicCompiled, MossLayoutTranslator.ToModelJson(stub.Layout, Presets(), 128, 128));
        }
        finally
        {
            (TaskRegistry.VideoPollInterval, TaskRegistry.VideoPollIntervalMax, TaskRegistry.LocalPollInterval) = saved;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Structured_CharacterLabel_PreservedThroughStoreAndTranslation()
    {
        const string input =
            """{"width":128,"height":128,"summary":{"caption":"A character portrait screen."},"items":[{"id":"hero","label":"character","caption":"young knight in silver armour","rect":{"x":16,"y":16,"w":64,"h":96}}]}""";
        var dir = TempDir();
        var saved = (TaskRegistry.VideoPollInterval, TaskRegistry.VideoPollIntervalMax, TaskRegistry.LocalPollInterval);
        TaskRegistry.VideoPollInterval = TimeSpan.FromMilliseconds(1);
        TaskRegistry.VideoPollIntervalMax = TimeSpan.FromMilliseconds(1);
        TaskRegistry.LocalPollInterval = TimeSpan.FromMilliseconds(1);
        try
        {
            var (app, screenId) = Setup(dir);
            var stub = RegisterCaptureProvider(app);
            var res = await WriteLayoutRaw(app, screenId, Wrap(input));
            Assert.Contains("\"ok\":true", res);

            var taskId = await SubmitGenerate(app, screenId);
            await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
            Assert.NotNull(stub.Layout);
            var compiled = MossLayoutTranslator.ToModelJson(stub.Layout!, Presets(), 128, 128);
            Assert.Contains("\"label\":\"character\"", compiled);
            Assert.DoesNotContain("\"hero\"", compiled);
        }
        finally
        {
            (TaskRegistry.VideoPollInterval, TaskRegistry.VideoPollIntervalMax, TaskRegistry.LocalPollInterval) = saved;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Structured_TextLabelWithoutText_Rejected()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = Setup(dir);
            var res = await WriteLayoutRaw(app, screenId, Wrap(
                """{"width":128,"height":64,"summary":{"caption":"A title screen."},"items":[{"label":"text","caption":"serif title","rect":{"x":8,"y":8,"w":64,"h":16}}]}"""));
            Assert.Contains("text 类，必须带非空 text", RejectedError(res));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Structured_ItemWithoutCaption_Rejected()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = Setup(dir);
            var res = await WriteLayoutRaw(app, screenId, Wrap(
                """{"width":128,"height":128,"summary":{"caption":"A button screen."},"items":[{"label":"object","rect":{"x":0,"y":0,"w":64,"h":32}}]}"""));
            Assert.Equal("items[0] 的 caption 为空：写这一块长什么样（生图靠它知道该画成什么）", RejectedError(res));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Structured_SummaryCaptionMissing_Rejected()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = Setup(dir);
            var res = await WriteLayoutRaw(app, screenId, Wrap(
                """{"width":128,"height":128,"summary":{"canvas":"single"},"items":[{"label":"object","caption":"gold button","rect":{"x":0,"y":0,"w":64,"h":32}}]}"""));
            Assert.Contains("\"ok\":false", res);
            Assert.Contains("summary.caption 为空", RejectedError(res));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Structured_CanvasMissing_RejectedWithLiteralError()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = Setup(dir);
            var res = await WriteLayoutRaw(app, screenId, Wrap(
                """{"summary":{"caption":"A label."},"items":[{"label":"text","caption":"plain label","text":"HI","rect":{"x":0,"y":0,"w":100,"h":50}}]}"""));
            Assert.Equal("画布尺寸还没定：版面的 width/height 必须给（16 的倍数）", RejectedError(res));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Structured_CanvasNot16Multiple_RejectedWithLiteralError()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = Setup(dir);
            var res = await WriteLayoutRaw(app, screenId, Wrap(
                """{"width":100,"height":64,"summary":{"caption":"A label."},"items":[{"label":"object","caption":"plain panel","rect":{"x":0,"y":0,"w":64,"h":32}}]}"""));
            Assert.Equal("画布宽=100 不是 16 的倍数（最近合法值：向下 96、向上 112）。生图的硬约束：画布宽高都必须是 16 的倍数，不自动取整，按上面的值选好宽高一次重调。", RejectedError(res));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void Structured_ReadBack_LiteralRects_AndProblemNull()
    {
        var rects = ScreenLayout.Read(StructuredBasic).Items.Select(r => (r.Rect.X, r.Rect.Y, r.Rect.W, r.Rect.H)).ToArray();
        Assert.Equal(new[] { (0, 0, 128, 128), (32, 48, 64, 24) }, rects);
        Assert.Null(ScreenLayout.ProblemOf(JsonNode.Parse(StructuredBasic)));
    }

    // ─────────────────────────── 测试装配 ───────────────────────────

    sealed class CapturingTaskProvider : IImageTaskProvider, IKeylessProvider
    {
        public string? Prompt;
        public MossLayoutDoc? Layout;
        public string Adapter => "mock_task_capture";

        public Task<string> SubmitAsync(ImageTaskRequest request, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
        {
            Prompt = request.Prompt;
            Layout = request.Layout;
            return Task.FromResult("stub-" + Guid.NewGuid().ToString("N")[..8]);
        }

        public Task<ImageTaskPollResult> PollAsync(string providerTaskId, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
        {
            using var bmp = new SKBitmap(32, 32);
            bmp.Erase(new SKColor(120, 160, 200, 255));
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            var png = data.ToArray();
            return Task.FromResult(ImageTaskPollResult.Ok((_, _) => Task.FromResult(png), "png"));
        }
    }

    static CapturingTaskProvider RegisterCaptureProvider(StudioApp app)
    {
        var stub = new CapturingTaskProvider();
        app.Providers.Register(stub);
        app.Config.Apply(new List<Provider>
        {
            new()
            {
                ProviderId = "capture", DisplayName = "Capture", BaseUrl = "http://capture.invalid", KeyEnvVar = "",
                Models = new[]
                {
                    new ProviderModel
                    {
                        Id = "capture-model", DisplayName = "Capture", Type = "image", Adapter = stub.Adapter,
                        Capabilities = new ModelCapabilities(),
                    },
                },
            },
        }, null, new Dictionary<string, string>(StringComparer.Ordinal));
        return stub;
    }

    static async Task<string> SubmitGenerate(StudioApp app, string screenId)
    {
        var res = await Send(app.Router, "POST", "/api/ui-split/generate", null, null,
            JsonSerializer.Serialize(new { screenId, providerId = "capture", modelId = "capture-model" }));
        Assert.Equal(200, res.Status);
        using var body = JsonDocument.Parse(res.BodyText!);
        return body.RootElement.GetProperty("taskId").GetString()!;
    }

    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-moss-equiv-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static async Task<ApiResponse> Send(ApiRouter router, string method, string path, string? query, string? _,
        string? body = null)
    {
        var req = new ApiRequest { Method = method, Path = path, Query = query ?? "", Body = body ?? "" };
        var res = await router.DispatchAsync(req, default);
        Assert.NotNull(res);
        return res!;
    }

    static (StudioApp App, string ScreenId) Setup(string dir)
    {
        var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
        var app = new StudioApp(db, new Options { Root = dir });
        app.Db.CreateScreen("scr_moss_equiv", "新建界面", DateTime.UtcNow.ToString("o"));
        return (app, "scr_moss_equiv");
    }

    static async Task<string> WriteLayoutRaw(StudioApp app, string screenId, string argsJson)
    {
        var tools = new AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId };
        return await tools.ExecuteAsync("ui_split_layout", argsJson);
    }
}
