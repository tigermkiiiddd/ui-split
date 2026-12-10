using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Tasks;
using SpritePipeline.Core.UiSplit;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 编辑器 AI 编辑路由的派发级回归（不监听端口；StudioApp 直接 DispatchAsync）。
///
/// 四个动作（identity = screenId）：
/// - POST /api/editor/text-render：文字渲染 + 放置 + 变体落盘，缺文字框/缺 screenId 如实 400；
/// - POST /api/editor/inpaint：蒙版必填 → 任务通道 → 同步回 editedVariantId；
/// - POST /api/editor/outpaint：扩图量由源图透明边距量出（无透明边距 = 400），成品带 pads；
/// - POST /api/editor/remove-split：抠图提示词非空（CutoutPromptRules 判定）→ 两张产物；
/// 以及同族薄路由 GET /api/fonts、POST /api/layerdoc/apply-remove-split。
///
/// 任务通道用测试内 stub（adapter=mock_task）：Submit 立即返回、首次轮询即成功，
/// 不碰真 ComfyUI/云厂商。轮询静态间隔在串行集合里压到 1ms。
/// </summary>
[CollectionDefinition("ui-split-editor-serial", DisableParallelization = true)]
public sealed class EditorSerialCollection
{
}

[Collection("ui-split-editor-serial")]
public class EditorRoutesTest
{
    // ─────────────────────────── 测试装配 ───────────────────────────

    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-editor-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static async Task<ApiResponse> Send(ApiRouter router, string method, string path, string? body = null)
    {
        // 与 HttpServer 同口径拆 path/query：路由按 (method, 不含 query 的 path) 精确匹配。
        var qAt = path.IndexOf('?');
        var req = new ApiRequest
        {
            Method = method,
            Path = qAt >= 0 ? path[..qAt] : path,
            Query = qAt >= 0 ? path[(qAt + 1)..] : "",
            Body = body ?? "",
        };
        var res = await router.DispatchAsync(req, default);
        Assert.NotNull(res);
        return res!;
    }

    static JsonElement JsonOf(ApiResponse res)
    {
        using var doc = JsonDocument.Parse(res.BodyText!);
        return doc.RootElement.Clone();
    }

    /// <summary>不透明纯色图（扩图用：无透明边距 → 没有可扩区域）。</summary>
    static byte[] OpaquePng(int w = 64, int h = 48)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(new SKColor(120, 160, 200, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>四周透明的图（中间约 1/4 面积不透明）：扩图能量出四边透明边距。</summary>
    static byte[] PaddedPng(int w = 64, int h = 48)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(SKColors.Transparent);
        // 内芯按 1/4..3/4 铺（64×48 → 16..48 / 12..36；32×32 → 8..24），四边都留出透明带。
        var x0 = w / 4;
        var x1 = w * 3 / 4;
        var y0 = h / 4;
        var y1 = h * 3 / 4;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
                bmp.SetPixel(x, y, new SKColor(200, 80, 60, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    static string B64(byte[] bytes) => "data:image/png;base64," + Convert.ToBase64String(bytes);

    /// <summary>
    /// 测试装配：一条 screen + 一个 stub 任务式 Provider（三个编辑器角色全挂在它上面）。
    /// 不装 providers.json（临时根没有该文件），配置直接 Apply——与 Reload 落运行态同口径。
    /// </summary>
    static (StudioApp App, string ScreenId) BuildApp(string dir, string[] roles)
    {
        var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
        var app = new StudioApp(db, new Options { Root = dir });
        app.Providers.Register(new StubTaskProvider());
        app.Config.Apply(new List<Provider>
        {
            new()
            {
                ProviderId = "stub",
                DisplayName = "Stub 任务式",
                BaseUrl = "http://stub.invalid",
                // 免鉴权：本地 ComfyUI 同形（keyEnvVar 空），避免测试需要 .env。
                KeyEnvVar = "",
                Models = new[]
                {
                    new ProviderModel
                    {
                        Id = "stub-edit",
                        DisplayName = "Stub 编辑模型",
                        Type = "image",
                        Adapter = StubTaskProvider.AdapterId,
                        Capabilities = new ModelCapabilities
                        {
                            Tasks = roles,
                            SupportsMaskLayer = true,
                            PromptOptional = false,
                            MaxRefs = 1,
                            MaxSampleEdgeDefault = 2048,
                            ColorRestoreDefault = 1,
                            MaskFillDefault = true,
                            StepsDefault = 9,
                        },
                    },
                },
            },
        }, null, new Dictionary<string, string>(StringComparer.Ordinal));

        var now = DateTime.UtcNow.ToString("o");
        app.Db.CreateScreen("scr_editor", "编辑界面", now);
        return (app, "scr_editor");
    }

    /// <summary>把任务轮询间隔压到 1ms（串行集合内独占，finally 恢复）。</summary>
    static (TimeSpan Video, TimeSpan VideoMax, TimeSpan Local) ShortenPolling()
    {
        var saved = (TaskRegistry.VideoPollInterval, TaskRegistry.VideoPollIntervalMax, TaskRegistry.LocalPollInterval);
        TaskRegistry.VideoPollInterval = TimeSpan.FromMilliseconds(1);
        TaskRegistry.VideoPollIntervalMax = TimeSpan.FromMilliseconds(1);
        TaskRegistry.LocalPollInterval = TimeSpan.FromMilliseconds(1);
        return saved;
    }

    static void RestorePolling((TimeSpan Video, TimeSpan VideoMax, TimeSpan Local) saved)
    {
        TaskRegistry.VideoPollInterval = saved.Video;
        TaskRegistry.VideoPollIntervalMax = saved.VideoMax;
        TaskRegistry.LocalPollInterval = saved.Local;
    }

    /// <summary>
    /// 测试用任务式 Provider：Submit 返回假厂商 id，首次轮询即成功，产物张数由构造参数定
    /// （移除拆图要 2 张：背景 + 抠图；其它角色 1 张）。
    /// </summary>
    sealed class StubTaskProvider : IImageTaskProvider, IKeylessProvider
    {
        public const string AdapterId = "mock_task";
        public string Adapter => AdapterId;

        public Task<string> SubmitAsync(ImageTaskRequest request, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
            => Task.FromResult("stub-" + Guid.NewGuid().ToString("N")[..8]);

        public Task<ImageTaskPollResult> PollAsync(string providerTaskId, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
        {
            // remove_split 的两个产物（背景 / 透明抠图），其它角色 1 张。
            var png = OpaquePng(32, 32);
            var cutout = PaddedPng(32, 32);
            return Task.FromResult(ImageTaskPollResult.OkMany(
                (_, _) => Task.FromResult(new[] { png, cutout }), "png"));
        }
    }

    // ─────────────────────────── /api/editor/text-render ───────────────────────────

    [Fact]
    public async Task TextRender_RejectsMissingScreenId()
    {
        var dir = TempDir();
        try
        {
            var (app, _) = BuildApp(dir, Array.Empty<string>());
            var res = await Send(app.Router, "POST", "/api/editor/text-render", JsonSerializer.Serialize(new
            {
                content = "文字",
                fontSize = 32,
                box = new { x = 10, y = 20 },
            }));
            Assert.Equal(400, res.Status);
            Assert.Contains("screenId required", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TextRender_RejectsUnknownScreen()
    {
        var dir = TempDir();
        try
        {
            var (app, _) = BuildApp(dir, Array.Empty<string>());
            var res = await Send(app.Router, "POST", "/api/editor/text-render", JsonSerializer.Serialize(new
            {
                screenId = "scr_nope",
                content = "文字",
                fontSize = 32,
                box = new { x = 10, y = 20 },
            }));
            Assert.Equal(404, res.Status);
            Assert.Contains("screen 不存在", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TextRender_RejectsMissingBox_AndMissingFontSize()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, Array.Empty<string>());

            // 缺文字框：明确 400（曾缺省落画布左上，文字「按画布对齐」挤成一堆）。
            var noBox = await Send(app.Router, "POST", "/api/editor/text-render", JsonSerializer.Serialize(new
            {
                screenId,
                content = "文字",
                fontSize = 32,
            }));
            Assert.Equal(400, noBox.Status);
            Assert.Contains("缺文字框", JsonOf(noBox).GetProperty("error").GetString());

            // 缺字号：拒绝，不自动定字号。
            var noSize = await Send(app.Router, "POST", "/api/editor/text-render", JsonSerializer.Serialize(new
            {
                screenId,
                content = "文字",
                box = new { x = 0, y = 0 },
            }));
            Assert.Equal(400, noSize.Status);
            Assert.Contains("字号必填", JsonOf(noSize).GetProperty("error").GetString());

            // 空内容同理（TextRender 一处判定）。
            var noContent = await Send(app.Router, "POST", "/api/editor/text-render", JsonSerializer.Serialize(new
            {
                screenId,
                content = "  ",
                fontSize = 32,
                box = new { x = 0, y = 0 },
            }));
            Assert.Equal(400, noContent.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TextRender_RendersBitmaps_AndServesItBack()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, Array.Empty<string>());
            var res = await Send(app.Router, "POST", "/api/editor/text-render", JsonSerializer.Serialize(new
            {
                screenId,
                content = "H",
                fontSize = 64,
                fill = new { type = "solid", color = "#ffffff" },
                hAlign = "center",
                vAlign = "middle",
                box = new { x = 100, y = 40, w = 200, h = 80 },
            }));
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.True(body.GetProperty("ok").GetBoolean());

            var variantId = body.GetProperty("variantId").GetString()!;
            Assert.StartsWith("scr_" + screenId + "/", variantId);
            Assert.Equal("/api/gen?id=" + variantId, body.GetProperty("url").GetString());

            // 位图尺寸 = 墨迹 + 两侧 pad（字号 64 → pad 至少 9.6）；放置结果按 box 居中。
            Assert.True(body.GetProperty("width").GetInt32() > 0);
            Assert.True(body.GetProperty("height").GetInt32() > 0);
            Assert.True(body.GetProperty("layerX").GetInt32() >= 0);
            Assert.True(body.GetProperty("layerY").GetInt32() >= 0);
            // 超框报告在响应里（前端属��面板据此提示，不自动缩放）。
            var fit = body.GetProperty("fit");
            Assert.True(fit.GetProperty("inkW").GetDouble() > 0);

            // 产物真的落进资产通道（前端凭 url 立刻能取回像素）：
            // /api/gen 对大文件走 FileBodyPath 流式直出（Range 支持），纯字节走 BodyBytes——两条都算送达。
            var served = await Send(app.Router, "GET", body.GetProperty("url").GetString()!);
            Assert.Equal(200, served.Status);
            var bytes = served.BodyBytes is { Length: > 0 } b ? b
                : served.FileBodyPath is { } p && File.Exists(p) ? File.ReadAllBytes(p)
                : null;
            Assert.NotNull(bytes);

            // **真出图**核对：产物必须是可解码 PNG，且尺寸与响应回执一致（不是空壳/占位字节）。
            using var bmp = SKBitmap.Decode(bytes);
            Assert.NotNull(bmp);
            Assert.Equal(body.GetProperty("width").GetInt32(), bmp!.Width);
            Assert.Equal(body.GetProperty("height").GetInt32(), bmp.Height);
            // 有透明背景（文字位图不是纯色块）：至少一个像素 alpha=0，且至少一个像素有可见笔画。
            var hasTransparent = false;
            var hasInk = false;
            for (var y = 0; y < bmp.Height && !(hasTransparent && hasInk); y++)
                for (var x = 0; x < bmp.Width; x++)
                {
                    var a = bmp.GetPixel(x, y).Alpha;
                    if (a == 0) hasTransparent = true;
                    else if (a > 128) hasInk = true;
                    if (hasTransparent && hasInk) break;
                }
            Assert.True(hasTransparent, "文字位图应是透明底（层合成时按像素层叠加）");
            Assert.True(hasInk, "文字位图必须有可见笔画（渲染真的画了字）");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── /api/fonts ───────────────────────────

    [Fact]
    public async Task Fonts_ListsSystemFamilies()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, Array.Empty<string>());
            var res = await Send(app.Router, "GET", $"/api/fonts?screenId={screenId}");
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.True(body.GetProperty("ok").GetBoolean());
            // 系统字体至少有 1 个族（容器里由 fonts-noto-cjk 提供，桌面由系统提供）。
            Assert.True(body.GetProperty("system").GetArrayLength() > 0);
            Assert.Equal(0, body.GetProperty("user").GetArrayLength());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── /api/editor/inpaint ───────────────────────────

    [Fact]
    public async Task Inpaint_RejectsMissingMask()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, new[] { "editor_inpaint" });
            var res = await Send(app.Router, "POST", $"/api/editor/inpaint?screenId={screenId}", JsonSerializer.Serialize(new
            {
                sourceBase64 = B64(OpaquePng()),
                prompt = "把红色换成蓝色",
            }));
            Assert.Equal(400, res.Status);
            Assert.Contains("maskRef 或 maskBase64 必填", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Inpaint_RejectsMissingSource()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, new[] { "editor_inpaint" });
            var res = await Send(app.Router, "POST", $"/api/editor/inpaint?screenId={screenId}", JsonSerializer.Serialize(new
            {
                maskBase64 = B64(PaddedPng()),
                prompt = "x",
            }));
            Assert.Equal(400, res.Status);
            Assert.Contains("sourceRef 或 sourceBase64 必填", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Inpaint_ReturnsEditedVariant_ThroughTaskChannel()
    {
        var dir = TempDir();
        var saved = ShortenPolling();
        try
        {
            var (app, screenId) = BuildApp(dir, new[] { "editor_inpaint" });
            var res = await Send(app.Router, "POST", $"/api/editor/inpaint?screenId={screenId}", JsonSerializer.Serialize(new
            {
                sourceBase64 = B64(OpaquePng()),
                // 蒙版极性：透明 = 涂过 = 编辑区（编辑器黑笔 destination-out 削 alpha），后端原样透传。
                maskBase64 = B64(PaddedPng()),
                prompt = "把中间那块换成蓝色",
                steps = 9,
                seed = 7,
            }));
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.True(body.GetProperty("ok").GetBoolean());
            Assert.StartsWith("task_", body.GetProperty("taskId").GetString());
            var edited = body.GetProperty("editedVariantId").GetString()!;
            Assert.StartsWith("scr_" + screenId + "/", edited);
            Assert.Equal(32, body.GetProperty("width").GetInt32());
            Assert.Equal(32, body.GetProperty("height").GetInt32());

            // 任务进了记录（编辑器是同步语义，但底层仍是任务通道：有 taskId、可在记录面板查）。
            var taskId = body.GetProperty("taskId").GetString()!;
            var rec = await Send(app.Router, "GET", $"/api/tasks?taskId={taskId}");
            Assert.Equal(200, rec.Status);
            Assert.Equal("done", JsonOf(rec).GetProperty("status").GetString());
            Assert.Equal("editor_inpaint", JsonOf(rec).GetProperty("record").GetProperty("role").GetString());
        }
        finally
        {
            RestorePolling(saved);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── /api/editor/outpaint ───────────────────────────

    [Fact]
    public async Task Outpaint_RejectsNoTransparentMargin()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, new[] { "editor_outpaint" });
            var res = await Send(app.Router, "POST", $"/api/editor/outpaint?screenId={screenId}", JsonSerializer.Serialize(new
            {
                sourceBase64 = B64(OpaquePng()),
                prompt = "天空向外延展",
            }));
            Assert.Equal(400, res.Status);
            Assert.Contains("没有可扩的区域", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Outpaint_RejectsBlankPrompt()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, new[] { "editor_outpaint" });
            var res = await Send(app.Router, "POST", $"/api/editor/outpaint?screenId={screenId}", JsonSerializer.Serialize(new
            {
                sourceBase64 = B64(PaddedPng()),
                prompt = "   ",
            }));
            Assert.Equal(400, res.Status);
            Assert.Contains("扩图描述必填", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Outpaint_ReturnsVariantWithMeasuredPads()
    {
        var dir = TempDir();
        var saved = ShortenPolling();
        try
        {
            var (app, screenId) = BuildApp(dir, new[] { "editor_outpaint" });
            var src = PaddedPng(64, 48); // 内容占中间一半 → 四边 (16,16,12,12)
            var res = await Send(app.Router, "POST", $"/api/editor/outpaint?screenId={screenId}", JsonSerializer.Serialize(new
            {
                sourceBase64 = B64(src),
                prompt = "背景向外自然延展，保持原有光影",
            }));
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.True(body.GetProperty("ok").GetBoolean());
            Assert.StartsWith("task_", body.GetProperty("taskId").GetString());
            Assert.StartsWith("scr_" + screenId + "/", body.GetProperty("variantId").GetString());

            // 扩图量由后端量源图透明边距得出（前端不传像素）。
            var pads = body.GetProperty("pads");
            Assert.Equal(16, pads.GetProperty("left").GetInt32());
            Assert.Equal(16, pads.GetProperty("right").GetInt32());
            Assert.Equal(12, pads.GetProperty("top").GetInt32());
            Assert.Equal(12, pads.GetProperty("bottom").GetInt32());
            // generated pads 是喂模型的取整值（≥ wanted，且总尺寸对齐 16）。
            var gen = body.GetProperty("generatedPads");
            Assert.True(gen.GetProperty("left").GetInt32() >= pads.GetProperty("left").GetInt32());
            Assert.True(gen.GetProperty("bottom").GetInt32() >= pads.GetProperty("bottom").GetInt32());
            var totalW = 64 + gen.GetProperty("left").GetInt32() + gen.GetProperty("right").GetInt32();
            var totalH = 48 + gen.GetProperty("top").GetInt32() + gen.GetProperty("bottom").GetInt32();
            Assert.Equal(0, totalW % 16);
            Assert.Equal(0, totalH % 16);
        }
        finally
        {
            RestorePolling(saved);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── /api/editor/remove-split ───────────────────────────

    [Fact]
    public async Task RemoveSplit_RejectsBlankCutoutPrompt()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, new[] { "remove_split" });
            var res = await Send(app.Router, "POST", $"/api/editor/remove-split?screenId={screenId}", JsonSerializer.Serialize(new
            {
                sourceBase64 = B64(OpaquePng()),
                maskBase64 = B64(PaddedPng()),
                cutoutPrompt = "   ",
            }));
            Assert.Equal(400, res.Status);
            Assert.Contains("抠图提示词不能为空", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RemoveSplit_ReturnsBackgroundAndCutout()
    {
        var dir = TempDir();
        var saved = ShortenPolling();
        try
        {
            var (app, screenId) = BuildApp(dir, new[] { "remove_split" });
            var res = await Send(app.Router, "POST", $"/api/editor/remove-split?screenId={screenId}", JsonSerializer.Serialize(new
            {
                sourceBase64 = B64(OpaquePng()),
                maskBase64 = B64(PaddedPng()),
                prompt = "",
                cutoutPrompt = "金黄色圆形金币图标",
                bbox = new { x = 4, y = 6, w = 10, h = 12 },
            }));
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.True(body.GetProperty("ok").GetBoolean());
            Assert.StartsWith("scr_" + screenId + "/", body.GetProperty("backgroundVariantId").GetString());
            Assert.StartsWith("scr_" + screenId + "/", body.GetProperty("cutoutVariantId").GetString());
            Assert.Equal(32, body.GetProperty("width").GetInt32());
            Assert.Equal(32, body.GetProperty("cutoutWidth").GetInt32());
            // 任务记录没带裁剪框（stub 不产出）→ 用请求体 bbox。
            var bbox = body.GetProperty("bbox");
            Assert.Equal(4, bbox.GetProperty("x").GetInt32());
            Assert.Equal(6, bbox.GetProperty("y").GetInt32());
            Assert.Equal(10, bbox.GetProperty("w").GetInt32());
            Assert.Equal(12, bbox.GetProperty("h").GetInt32());
        }
        finally
        {
            RestorePolling(saved);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── /api/layerdoc/apply-remove-split ───────────────────────────

    [Fact]
    public async Task ApplyRemoveSplit_RejectsMissingArgs()
    {
        var dir = TempDir();
        try
        {
            var (app, _) = BuildApp(dir, Array.Empty<string>());
            var noDoc = await Send(app.Router, "POST", "/api/layerdoc/apply-remove-split",
                JsonSerializer.Serialize(new { targetLayerId = "L1", cutoutUrl = "/api/gen?id=x" }));
            Assert.Equal(400, noDoc.Status);
            Assert.Contains("docJson 必填", JsonOf(noDoc).GetProperty("error").GetString());

            var doc = """{"canvas":{"w":100,"h":80},"layers":[{"id":"L1","kind":"pixel","name":"底图","x":0,"y":0,"w":100,"h":80}]}""";
            var noCutout = await Send(app.Router, "POST", "/api/layerdoc/apply-remove-split",
                JsonSerializer.Serialize(new { docJson = doc, targetLayerId = "L1" }));
            Assert.Equal(400, noCutout.Status);
            Assert.Contains("cutoutUrl 必填", JsonOf(noCutout).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApplyRemoveSplit_InsertsSmartLayer()
    {
        var dir = TempDir();
        try
        {
            var (app, _) = BuildApp(dir, Array.Empty<string>());
            var doc = """{"canvas":{"w":100,"h":80},"layers":[{"id":"L1","kind":"pixel","name":"底图","x":0,"y":0,"w":100,"h":80,"url":"/api/gen?id=a"}]}""";
            var res = await Send(app.Router, "POST", "/api/layerdoc/apply-remove-split", JsonSerializer.Serialize(new
            {
                docJson = doc,
                targetLayerId = "L1",
                repairedUrl = "/api/gen?id=bg",
                cutoutUrl = "/api/gen?id=cut",
                srcW = 40,
                srcH = 30,
                x = 10,
                y = 12,
                w = 40,
                h = 30,
            }));
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.True(body.GetProperty("ok").GetBoolean());
            var smartLayerId = body.GetProperty("smartLayerId").GetString()!;
            Assert.False(string.IsNullOrEmpty(smartLayerId));
            using var outDoc = JsonDocument.Parse(body.GetProperty("docJson").GetString()!);
            var layers = outDoc.RootElement.GetProperty("layers");
            // 原层换修复底图 + 新增智能层（规则单源在共享层 LayerDocOps）。
            Assert.Equal(2, layers.GetArrayLength());
            Assert.Equal("/api/gen?id=bg", layers[0].GetProperty("url").GetString());
            Assert.Equal("/api/gen?id=cut", layers[1].GetProperty("url").GetString());
            Assert.Equal(smartLayerId, layers[1].GetProperty("id").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── 能力-实现一致（§16）：角色缺失如�� 503 ───────────────────────────

    [Fact]
    public async Task Inpaint_ReportsMissingRole_As503()
    {
        var dir = TempDir();
        try
        {
            // 角色没配：明确 503 + 「未在任何模型上声明」，不静默降级到别的模型。
            var (app, screenId) = BuildApp(dir, new[] { "remove_split" });
            var res = await Send(app.Router, "POST", $"/api/editor/inpaint?screenId={screenId}", JsonSerializer.Serialize(new
            {
                sourceBase64 = B64(OpaquePng()),
                maskBase64 = B64(PaddedPng()),
                prompt = "x",
            }));
            Assert.Equal(503, res.Status);
            Assert.Contains("editor_inpaint", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task EditorRoutes_AreAllRegistered()
    {
        var dir = TempDir();
        try
        {
            var (app, _) = BuildApp(dir, Array.Empty<string>());
            // 派发层核对：缺一条就是前端「unknown api」。用空 body 直接打，只要求不是 404。
            foreach (var (method, path) in new[]
                     {
                         ("GET", "/api/fonts"),
                         ("GET", "/api/cutout-prompts"),
                         ("GET", "/api/style-presets"),
                         ("POST", "/api/editor/text-render"),
                         ("POST", "/api/editor/inpaint"),
                         ("POST", "/api/editor/outpaint"),
                         ("POST", "/api/editor/remove-split"),
                         ("POST", "/api/layerdoc/apply-remove-split"),
                     })
            {
                var res = await Send(app.Router, method, path);
                Assert.NotNull(res);
                Assert.NotEqual(404, res.Status);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── 词库路由（单源 config，§13） ───────────────────────────

    /// <summary>
    /// 从**测试程序集自身位置**向上逐级找仓库根（标志 = 同时有 ui-split/config 与 shared/UiSplitPixels）。
    /// 不能用 AppContext.BaseDirectory：本仓库环境跑的是 xunit.console.dll（在 ~/.nuget 下），
    /// 那个值是 runner 目录而不是测试程序集目录。不写死层数：Release/Debug、不同 TFM 深度都会变。
    /// </summary>
    static string FindRepoRoot()
    {
        var testAssembly = typeof(EditorRoutesTest).Assembly.Location;
        for (var probe = new DirectoryInfo(Path.GetDirectoryName(testAssembly)!); probe != null; probe = probe.Parent)
        {
            if (Directory.Exists(Path.Combine(probe.FullName, "ui-split", "config"))
                && Directory.Exists(Path.Combine(probe.FullName, "shared", "UiSplitPixels")))
                return probe.FullName;
        }
        throw new InvalidOperationException($"从 {testAssembly} 向上找不到仓库根（需含 ui-split/config 与 shared/UiSplitPixels）");
    }

    /// <summary>
    /// 把仓库里的两个词库文件逐字拷进临时根——测试要验真实词库的形状，
    /// 不在夹具里另写一份（那就是第二份词库，正是本次要消灭的东西）。
    /// </summary>
    static void CopyPresetConfigs(string dir)
    {
        var repoRoot = FindRepoRoot();
        var cfgDir = Path.Combine(dir, "config");
        Directory.CreateDirectory(cfgDir);
        foreach (var name in new[] { "cutout_prompt_presets.json", "style_presets.json" })
        {
            var src = Path.Combine(repoRoot, "ui-split", "config", name);
            Assert.True(File.Exists(src), $"词库文件必须存在于 ui-split/config: {src}");
            File.Copy(src, Path.Combine(cfgDir, name), overwrite: true);
        }
    }

    [Fact]
    public async Task CutoutPrompts_ReturnsBackendCatalog()
    {
        var dir = TempDir();
        try
        {
            CopyPresetConfigs(dir);
            var (app, _) = BuildApp(dir, Array.Empty<string>());
            var res = await Send(app.Router, "GET", "/api/cutout-prompts");
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.True(body.GetProperty("ok").GetBoolean());

            // 前端契约（api.ts fetchCutoutPrompts）：targets/keepTail/completeBody/nearRemoveTemplate/keepShadowBody 平铺在顶层。
            var targets = body.GetProperty("targets");
            Assert.True(targets.GetArrayLength() >= 5);
            var first = targets[0];
            foreach (var field in new[] { "id", "label", "hint", "word", "placeholder" })
                Assert.True(first.TryGetProperty(field, out _), $"targets[0] 缺字段 {field}");
            Assert.Equal("subject", first.GetProperty("id").GetString());
            Assert.False(first.GetProperty("placeholder").GetBoolean());
            // 占位词条必须标 placeholder=true（前端据此拦「没换掉的占位」）。
            Assert.Contains(targets.EnumerateArray(), t => t.GetProperty("placeholder").GetBoolean());

            // 三段话术原样来自 config（非空、含中文），不是前端拼的。
            Assert.Contains("透明背景PNG", body.GetProperty("keepTail").GetString());
            Assert.Contains("移除{item}", body.GetProperty("nearRemoveTemplate").GetString());
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("completeBody").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("keepShadowBody").GetString()));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StylePresets_ReturnsBackendCatalog()
    {
        var dir = TempDir();
        try
        {
            CopyPresetConfigs(dir);
            var (app, _) = BuildApp(dir, Array.Empty<string>());
            var res = await Send(app.Router, "GET", "/api/style-presets");
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.True(body.GetProperty("ok").GetBoolean());

            // 前端契约（api.ts fetchStylePresets）：{ categories: [{id,label,tags:[{id,label,prompt}]}] }
            var cats = body.GetProperty("categories");
            Assert.True(cats.GetArrayLength() >= 5);
            var art = cats.EnumerateArray().First(c => c.GetProperty("id").GetString() == "artStyle");
            Assert.Equal("画风", art.GetProperty("label").GetString());
            var tags = art.GetProperty("tags");
            Assert.True(tags.GetArrayLength() >= 10);
            var anime = tags.EnumerateArray().First(t => t.GetProperty("id").GetString() == "anime");
            Assert.Equal("动漫", anime.GetProperty("label").GetString());
            Assert.Equal("anime style", anime.GetProperty("prompt").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PresetRoutes_ReportMissingFile_As500()
    {
        var dir = TempDir();
        try
        {
            // 不拷词库：临时根没有 config/*.json。缺失必须如实 500 点名文件，不静默返空目录
            // （空目录会让前端把「词库坏了」看成「词库本来就是空的」）。
            var (app, _) = BuildApp(dir, Array.Empty<string>());

            var cutout = await Send(app.Router, "GET", "/api/cutout-prompts");
            Assert.Equal(500, cutout.Status);
            var cutoutErr = JsonOf(cutout).GetProperty("error").GetString()!;
            Assert.Contains("cutout_prompt_presets.json", cutoutErr);

            var style = await Send(app.Router, "GET", "/api/style-presets");
            Assert.Equal(500, style.Status);
            Assert.Contains("style_presets.json", JsonOf(style).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PresetRoutes_ReportBadJson_As500()
    {
        var dir = TempDir();
        try
        {
            var cfgDir = Path.Combine(dir, "config");
            Directory.CreateDirectory(cfgDir);
            // 坏 JSON（手改到一半的半截文件）：解析失败必须如实报，不吞成空词库。
            File.WriteAllText(Path.Combine(cfgDir, "cutout_prompt_presets.json"), "{ \"targets\": [ {");
            File.WriteAllText(Path.Combine(cfgDir, "style_presets.json"), "{ \"categories\": ");
            var (app, _) = BuildApp(dir, Array.Empty<string>());

            var cutout = await Send(app.Router, "GET", "/api/cutout-prompts");
            Assert.Equal(500, cutout.Status);
            Assert.Contains("解析失败", JsonOf(cutout).GetProperty("error").GetString());

            var style = await Send(app.Router, "GET", "/api/style-presets");
            Assert.Equal(500, style.Status);
            Assert.Contains("解析失败", JsonOf(style).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
