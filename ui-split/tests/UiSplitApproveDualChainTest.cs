using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.Tasks;
using SpritePipeline.Core.UiSplit;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 移除拆图双链（魔搭 cutout + remove，结果 = [背景, 抠图]）的一次提取→采用回归：
/// 采用之后，待审列表里不得再为同一元素派生出可采用的「待判断」候选。
/// 走与界面「采用」按钮同一条路由（POST /api/ui-split/apply?jobId&amp;elementId&amp;seq）。
/// </summary>
[Collection("ui-split-editor-serial")]
public class UiSplitApproveDualChainTest
{
    // 魔搭拆图条目的 adapter（cloud 通道只解析它）；测试里替换成 stub，回执形状同魔搭双链。
    const string SplitAdapter = "modelscope_image_task";
    const string GenerateAdapter = "mock_dual_generate";

    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-approve-dual-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static async Task<ApiResponse> Send(ApiRouter router, string method, string path, string? body = null)
    {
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

    static byte[] SolidPng(int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>从零出图的一次性 stub：给一张 128x128 底图（与画布同尺寸，框才落得进画面）。</summary>
    sealed class GenerateStub : IImageProvider, IKeylessProvider
    {
        public string Adapter => GenerateAdapter;

        public Task<ImageGenerateResult> GenerateAsync(ImageGenerateRequest request, Provider provider,
            ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
            => Task.FromResult(new ImageGenerateResult { Images = new[] { SolidPng(128, 128, new SKColor(90, 90, 90, 255)) } });
    }

    /// <summary>仿魔搭双链：提交即返回假厂商 id；轮询成功给两张图（0 背景整帧、1 抠图裁剪框尺寸 RGBA），CropRect 恒给。
    /// <see cref="Background"/> 可在两次提交之间改色，用来模拟重抠拿到不同的移除结果。</summary>
    sealed class DualChainStub : IImageTaskProvider, IKeylessProvider
    {
        public string Adapter => SplitAdapter;

        public SKColor Background = new(10, 200, 30, 255);

        public Task<string> SubmitAsync(ImageTaskRequest request, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
            => Task.FromResult("dual-" + Guid.NewGuid().ToString("N")[..8]);

        public int Polls;

        public Task<ImageTaskPollResult> PollAsync(string providerTaskId, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
        {
            // 真实双链要轮询多次（cutout 完成后才发 remove）：前两次仍在跑。
            if (Interlocked.Increment(ref Polls) < 3)
                return Task.FromResult(ImageTaskPollResult.PendingLike(VideoPollStatus.Running));
            var background = SolidPng(128, 128, Background);
            var cutout = SolidPng(32, 32, new SKColor(255, 0, 0, 255));
            var result = ImageTaskPollResult.OkMany((_, _) => Task.FromResult(new[] { background, cutout }), "png");
            result.CropRect = (40, 50, 32, 32);
            return Task.FromResult(result);
        }
    }

    /// <summary>
    /// 把仓库随附的拆图工作流模板拷进测试根：贴回口径按 <c>&lt;Root&gt;/config/comfyui_workflows/&lt;modelId&gt;.json</c> 读，
    /// stub 模型 id 已对齐真实模板 id（comfyui-qwen21-remove-split），缺模板 = 装配即炸。
    /// </summary>
    static void SeedRemoveSplitTemplate(string dir, [CallerFilePath] string file = "")
    {
        var repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, ".."));
        var src = Path.Combine(repo, "config", "comfyui_workflows", "comfyui-qwen21-remove-split.json");
        var dstDir = Path.Combine(dir, "config", "comfyui_workflows");
        Directory.CreateDirectory(dstDir);
        File.Copy(src, Path.Combine(dstDir, "comfyui-qwen21-remove-split.json"), overwrite: true);
    }

    /// <summary>测试装配：生图 stub + 拆图 stub（本地单用户：无通道闸，角色按 capabilities.tasks 直接解析）。</summary>
    static void ApplyProviders(StudioApp app) => app.Config.Apply(new List<Provider>
    {
        new()
        {
            ProviderId = "gen",
            DisplayName = "Gen 一次性",
            BaseUrl = "http://gen.invalid",
            KeyEnvVar = "",
            Models = new[]
            {
                new ProviderModel
                {
                    Id = "gen-image", DisplayName = "Gen 图像", Type = "image", Adapter = GenerateAdapter,
                    Capabilities = new ModelCapabilities { Tasks = new[] { "ui_generate" } },
                },
            },
        },
        new()
        {
            ProviderId = "split-stub",
            DisplayName = "拆图（stub）",
            BaseUrl = "http://split-stub.invalid",
            KeyEnvVar = "",
            Models = new[]
            {
                new ProviderModel
                {
                    Id = "comfyui-qwen21-remove-split", DisplayName = "拆图（stub）", Type = "image", Adapter = SplitAdapter,
                    Capabilities = new ModelCapabilities { Tasks = new[] { "remove_split" }, SupportsMaskLayer = true },
                },
            },
        },
    }, null, new Dictionary<string, string>(StringComparer.Ordinal));

    static (StudioApp App, string ScreenId) BuildApp(string dir, DualChainStub? dual = null)
    {
        var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
        var app = new StudioApp(db, new Options { Root = dir });
        SeedRemoveSplitTemplate(dir);
        app.Providers.Register(new GenerateStub());
        app.Providers.Register(dual ?? new DualChainStub());
        ApplyProviders(app);
        app.Db.CreateScreen("scr_dual_chain", "新建界面", DateTime.UtcNow.ToString("o"));
        return (app, "scr_dual_chain");
    }

    [Fact]
    public async Task ApproveDualChainExtract_LeavesNoPendingCandidate_ForSameElement()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir);
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            var layout = await new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId }
                .ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
                {
                    layout = new
                    {
                        width = 128, height = 128,
                        summary = new { caption = "按钮界面。" },
                        items = new object[] { new { label = "object", caption = "gold pill button", rect = new { x = 32, y = 48, w = 64, h = 24 } } },
                    },
                }));
            Assert.Contains("\"ok\":true", layout);

            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            var genTask = JsonOf(gen).GetProperty("taskId").GetString()!;
            await app.Tasks.WaitForCompletionAsync(genTask, TimeSpan.FromSeconds(60));

            var start = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试：不计费" }));
            Assert.Equal(200, start.Status);
            var jobId = JsonOf(start).GetProperty("jobId").GetString()!;

            var plan = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[] { new { name = "Magic火焰图标", category = "ui", bbox = new { x = 40, y = 50, w = 32, h = 32 } } },
            }));
            Assert.Equal(200, plan.Status);

            // 拆图走魔搭（cloud 通道）：提取一次 = 双链。
            ApplyProviders(app);
            var ext = await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "金币形状的圆形图标" }));
            Assert.Equal(200, ext.Status);
            var job = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            var taskId = job.Elements[0].Attempts.Single().TaskId!;
            var done = await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(60));
            Assert.Equal("done", done!.Record?.Status);

            // 结果出来：待审里 e01 正好一个候选（seq 1，待判断）。
            var before = await Send(app.Router, "GET", $"/api/ui-split/job?jobId={jobId}");
            var beforeStates = JsonOf(before).GetProperty("job").GetProperty("elements")[0].GetProperty("attempts")
                .EnumerateArray().Select(a => a.GetProperty("state").GetString()).ToList();
            Assert.Equal(new[] { "待判断" }, beforeStates);

            // 点「采用」：界面走的同一条路由。
            var apply = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1");
            Assert.True(apply.Status == 200, "采用应当成功: " + apply.BodyText);

            // 采用后：待审派生里 e01 不得再有「待判断」候选。
            var after = await Send(app.Router, "GET", $"/api/ui-split/job?jobId={jobId}");
            var afterEl = JsonOf(after).GetProperty("job").GetProperty("elements")[0];
            var afterStates = afterEl.GetProperty("attempts")
                .EnumerateArray().Select(a => (Seq: a.GetProperty("seq").GetInt32(), State: a.GetProperty("state").GetString())).ToList();
            Assert.DoesNotContain(afterStates, s => s.State == "待判断");

            // 底图贴回严格与发图外扩框（CropRect = 40,50,32x32）同框：
            // 窗内完整贴回、窗外零扫描/零污染，绝不把移除链在框外漂移到整帧 128x128 的像素污染进远处背景或相邻元素。
            var rect = afterEl.GetProperty("accepted").GetProperty("rect");
            Assert.Equal(40, rect.GetProperty("x").GetInt32());
            Assert.Equal(50, rect.GetProperty("y").GetInt32());
            Assert.Equal(32, rect.GetProperty("w").GetInt32());
            Assert.Equal(32, rect.GetProperty("h").GetInt32());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（2026-11-30）：采纳过之后再重抠、再采纳，底图必须照样贴回。
    /// 曾经的错误：元素已有采纳记录时跳过贴回（recutAccepted 分支），或贴回时按「当前底图 vs 本次输入」做三方比较
    /// （重抠的输入是智能重建画面、元素还带着，会把主体整块挡掉）。这里用两次不同颜色的移除结果坐实：
    /// 第二次采纳后，底图主体区域必须换成第二次的移除色。
    /// </summary>
    [Fact]
    public async Task ReApproveAfterRecut_PastesNewRemovalResultIntoBackground()
    {
        var dir = TempDir();
        try
        {
            var stub = new DualChainStub { Background = new SKColor(10, 200, 30, 255) };
            var (app, screenId) = BuildApp(dir, stub);
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            var layout = await new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId }
                .ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
                {
                    layout = new
                    {
                        width = 128, height = 128,
                        summary = new { caption = "按钮界面。" },
                        items = new object[] { new { label = "object", caption = "gold pill button", rect = new { x = 32, y = 48, w = 64, h = 24 } } },
                    },
                }));
            Assert.Contains("\"ok\":true", layout);

            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            var genTask = JsonOf(gen).GetProperty("taskId").GetString()!;
            await app.Tasks.WaitForCompletionAsync(genTask, TimeSpan.FromSeconds(60));
            var start = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试：不计费" }));
            Assert.Equal(200, start.Status);
            var jobId = JsonOf(start).GetProperty("jobId").GetString()!;
            var plan = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[] { new { name = "Magic火焰图标", category = "ui", bbox = new { x = 40, y = 50, w = 32, h = 32 } } },
            }));
            Assert.Equal(200, plan.Status);
            ApplyProviders(app);

            // 第一次：移除结果为绿 (10,200,30)，采纳。
            var firstGreen = new SKColor(10, 200, 30, 255);
            var ext1 = await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "金币形状的圆形图标" }));
            Assert.Equal(200, ext1.Status);
            var task1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Single().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(task1, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1")).Status);
            var afterFirst = JsonOf(await Send(app.Router, "GET", $"/api/ui-split/job?jobId={jobId}")).GetProperty("job").GetProperty("elements")[0];
            var bg1Url = afterFirst.GetProperty("accepted").GetProperty("afterBackgroundVariantId").GetString();
            Assert.False(string.IsNullOrEmpty(bg1Url));
            var center = (X: 64, Y: 64);
            Assert.Equal(firstGreen, LoadPixelByVariant(app, bg1Url!, center.X, center.Y));

            // 第二次：换成蓝色移除结果，重抠再采纳。
            var secondBlue = new SKColor(20, 40, 220, 255);
            stub.Background = secondBlue;
            var ext2 = await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "金币形状的圆形图标" }));
            Assert.Equal(200, ext2.Status);
            var job2 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            var task2 = job2.Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(task2, TimeSpan.FromSeconds(60)))!.Record?.Status);
            var seq2 = job2.Elements[0].Attempts.Last().Seq;
            var apply2 = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq={seq2}");
            Assert.True(apply2.Status == 200, "重抠后再采纳应当成功: " + apply2.BodyText);

            // 关键断言：第二次采纳的底图主体区域必须是第二次的移除色（不是第一次的绿，也不是没贴回的原图）。
            var afterSecond = JsonOf(await Send(app.Router, "GET", $"/api/ui-split/job?jobId={jobId}")).GetProperty("job").GetProperty("elements")[0];
            var bg2Url = afterSecond.GetProperty("accepted").GetProperty("afterBackgroundVariantId").GetString();
            Assert.False(string.IsNullOrEmpty(bg2Url));
            Assert.NotEqual(bg1Url, bg2Url);
            Assert.Equal(secondBlue, LoadPixelByVariant(app, bg2Url!, center.X, center.Y));

            // 回采历史（2026-11-30 用户定稿）：采纳过 seq1 后被 seq2 替换，现在把 seq1 再采回来——
            // 底图主体必须回到第一次的绿。后端只挡「采当前已采纳的同一次」（seq 不同即放行），
            // 贴回走同一条 O1 基准三方 + 领域保护。
            stub.Background = firstGreen;
            var applyBack = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1");
            Assert.True(applyBack.Status == 200, "回采历史尝试应当成功: " + applyBack.BodyText);
            var afterBack = JsonOf(await Send(app.Router, "GET", $"/api/ui-split/job?jobId={jobId}")).GetProperty("job").GetProperty("elements")[0];
            Assert.Equal(1, afterBack.GetProperty("accepted").GetProperty("seq").GetInt32());
            var bgBackUrl = afterBack.GetProperty("accepted").GetProperty("afterBackgroundVariantId").GetString();
            Assert.False(string.IsNullOrEmpty(bgBackUrl));
            Assert.Equal(firstGreen, LoadPixelByVariant(app, bgBackUrl!, center.X, center.Y));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>按变体 id（"screen/content/task/vN.png"）取产物字节并读一个像素（与采用落层同一存储）。</summary>
    static SKColor LoadPixelByVariant(StudioApp app, string variantId, int x, int y)
    {
        var bytes = app.Assets.Load(VariantId.Parse(variantId)) ?? throw new InvalidOperationException("产物字节取不到: " + variantId);
        using var bmp = SKBitmap.Decode(bytes) ?? throw new InvalidOperationException("产物无法解码: " + variantId);
        return bmp.GetPixel(x, y);
    }

    static byte[] PaintRectOn(byte[] basePng, BboxMask.Box rect, SKColor color)
    {
        using var bmp = SKBitmap.Decode(basePng)!;
        using var canvas = new SKCanvas(bmp);
        canvas.DrawRect(SKRect.Create(rect.X, rect.Y, rect.W, rect.H), new SKPaint { Color = color });
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>可控产物的拆图/局部编辑 stub：允许按次定制整帧输出，并记录收到的输入图供断言。</summary>
    sealed class ScriptedSplitStub : IImageTaskProvider, IKeylessProvider
    {
        public string Adapter => SplitAdapter;
        public Func<ImageTaskRequest, (byte[] Bg, byte[]? Cutout, (int X, int Y, int W, int H)? Crop)> Handler =
            _ => (SolidPng(128, 128, new SKColor(250, 250, 250, 255)), null, null);
        /// <summary>可选：单独指定移除链外扩框 RemoveCropRect（为空时沿用未填回执路径）。</summary>
        public Func<ImageTaskRequest, (int X, int Y, int W, int H)?>? RemoveCropOf;
        readonly ConcurrentDictionary<string, ImageTaskRequest> _reqs = new();

        public Task<string> SubmitAsync(ImageTaskRequest request, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
        {
            var id = "script-" + Guid.NewGuid().ToString("N")[..8];
            _reqs[id] = request;
            return Task.FromResult(id);
        }

        public Task<ImageTaskPollResult> PollAsync(string providerTaskId, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
        {
            var req = _reqs[providerTaskId];
            var (bg, cutout, crop) = Handler(req);
            var res = cutout != null
                ? ImageTaskPollResult.OkMany((_, _) => Task.FromResult(new[] { bg, cutout }), "png")
                : ImageTaskPollResult.Ok((_, _) => Task.FromResult(bg), "png");
            res.CropRect = crop;
            res.RemoveCropRect = RemoveCropOf?.Invoke(req);
            return Task.FromResult(res);
        }
    }

    static void ApplyProvidersWithEdit(StudioApp app) => app.Config.Apply(new List<Provider>
    {
        new()
        {
            ProviderId = "gen",
            DisplayName = "Gen 一次性",
            BaseUrl = "http://gen.invalid",
            KeyEnvVar = "",
            Models = new[]
            {
                new ProviderModel
                {
                    Id = "gen-image", DisplayName = "Gen 图像", Type = "image", Adapter = GenerateAdapter,
                    Capabilities = new ModelCapabilities { Tasks = new[] { "ui_generate" } },
                },
            },
        },
        new()
        {
            ProviderId = "split-stub",
            DisplayName = "拆图+局部编辑（stub）",
            BaseUrl = "http://split-stub.invalid",
            KeyEnvVar = "",
            Models = new[]
            {
                new ProviderModel
                {
                    Id = "comfyui-qwen21-remove-split", DisplayName = "拆图（stub）", Type = "image", Adapter = SplitAdapter,
                    Capabilities = new ModelCapabilities
                    {
                        Tasks = new[] { "remove_split", "editor_inpaint" },
                        SupportsMaskLayer = true,
                        PromptOptional = true,
                    },
                },
            },
        },
    }, null, new Dictionary<string, string>(StringComparer.Ordinal));

    /// <summary>
    /// 回归（#1 scr_21802a68 硬边事故）：局部编辑（editor_inpaint）采纳贴回必须走 GH_CropRestore 外扩+羽化口径，
    /// 不得在目标框边缘按 (0,0,0) 权重 1→0 硬切。
    /// </summary>
    [Fact]
    public async Task EditAdopt_AppliesCropRestoreExpandAndFeather_NoHardEdge()
    {
        var dir = TempDir();
        try
        {
            var stub = new ScriptedSplitStub
            {
                // 模拟整帧涂白（250,250,250）的编辑输出：若贴回走 (0,0,0) 硬切，框外 1px 立刻跌回 90；
                // 走 CropRestore (外扩4% + 羽化5%) 后，40x40 目标框外 1px 仍为 250（外扩），再外侧 2~3px 为平滑过渡值。
                Handler = _ => (SolidPng(128, 128, new SKColor(250, 250, 250, 255)), null, null),
            };
            var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            SeedRemoveSplitTemplate(dir);
            app.Providers.Register(new GenerateStub());
            app.Providers.Register(stub);
            ApplyProvidersWithEdit(app);
            const string screenId = "scr_edit_feather";
            app.Db.CreateScreen(screenId, "局部编辑羽化", DateTime.UtcNow.ToString("o"));

            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            var layout = await new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId }
                .ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
                {
                    layout = new
                    {
                        width = 128, height = 128,
                        summary = new { caption = "测试界面。" },
                        items = new object[] { new { label = "object", caption = "box", rect = new { x = 40, y = 40, w = 40, h = 40 } } },
                    },
                }));
            Assert.Contains("\"ok\":true", layout);
            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            await app.Tasks.WaitForCompletionAsync(JsonOf(gen).GetProperty("taskId").GetString()!, TimeSpan.FromSeconds(60));
            var start = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试" }));
            var jobId = JsonOf(start).GetProperty("jobId").GetString()!;

            ApplyProvidersWithEdit(app);
            var svc = UiSplitRuntime.Service(app);
            var snap = svc.Resolve(screenId, jobId);
            var sub = svc.Edit(snap, elementId: null, bbox: UiSplitBbox.From(40, 40, 40, 40),
                prompt: null, steps: null, seed: null, actor: "user");
            var done = await app.Tasks.WaitForCompletionAsync(sub.TaskId, TimeSpan.FromSeconds(60));
            Assert.Equal("done", done!.Record?.Status);

            var applied = svc.Apply(svc.Resolve(screenId, jobId),
                elementId: null, taskId: sub.TaskId, variantId: null, actor: "user");
            Assert.False(string.IsNullOrEmpty(applied.BackgroundVariantId));

            // 框内全白（250）；框外 1px 落在 4% 外扩（1.6px）内仍为 250；框外 2~3px 落在 5% 羽化（2.0px）带内应为中间过渡色；远处仍为原底 90。
            Assert.Equal(250, LoadPixelByVariant(app, applied.BackgroundVariantId!, 60, 60).Red);
            Assert.Equal(250, LoadPixelByVariant(app, applied.BackgroundVariantId!, 39, 60).Red);
            var featherPx = LoadPixelByVariant(app, applied.BackgroundVariantId!, 37, 60).Red;
            Assert.True(featherPx > 90 && featherPx < 250, $"框外羽化带像素应平滑过渡 (90..250)，实际 {featherPx}");
            Assert.Equal(90, LoadPixelByVariant(app, applied.BackgroundVariantId!, 10, 10).Red);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（#2 快照回滚语义 + 二次重抠不丢 Accepted.Before）：
    /// 1. 采纳 B(seq1, 窄范围清绿) → 采纳 C(左上角清紫) → 重抠 B(seq2, 宽范围失败亮绿块)并采纳；
    /// 2. 回采 B(seq1)：必须先撤销 seq2 写进底图的宽范围亮绿块（包括 seq1 未覆盖的外圈），再贴回 seq1；
    /// 3. C 区域必须原样保留（不被回滚抹掉）；
    /// 4. 再次重抠 B（seq3）：输入底图里 B 元素本体（红）必须仍在（验证 Accepted.Before 未被上次采纳后的图污染）。
    /// </summary>
    [Fact]
    public async Task RollbackAndRecut_UndoWiderResidue_PreservesOtherElements_AndKeepsBeforeIntact()
    {
        var dir = TempDir();
        try
        {
            var gray = new SKColor(90, 90, 90, 255);
            var bBody = new SKColor(220, 30, 30, 255);
            var cBody = new SKColor(230, 220, 20, 255);
            var bSeq1Green = new SKColor(20, 180, 40, 255);
            var bSeq2BadNeon = new SKColor(0, 255, 0, 255);
            var cPurple = new SKColor(160, 32, 240, 255);

            // 初始原图：灰底 + B(44,44,24x24 红) + C(4,4,16x16 黄)
            var origPng = PaintRectOn(
                PaintRectOn(SolidPng(128, 128, gray), new BboxMask.Box(44, 44, 24, 24), bBody),
                new BboxMask.Box(4, 4, 16, 16), cBody);

            var currentMode = "b1";
            byte[]? seq3ObservedInput = null;
            var stub = new ScriptedSplitStub
            {
                Handler = req =>
                {
                    var input = req.Refs[0];
                    if (currentMode == "b1")
                        return (PaintRectOn(input, new BboxMask.Box(40, 40, 32, 32), bSeq1Green),
                            SolidPng(32, 32, bBody), (40, 40, 32, 32));
                    if (currentMode == "c1")
                        return (PaintRectOn(input, new BboxMask.Box(0, 0, 24, 24), cPurple),
                            SolidPng(16, 16, cBody), (4, 4, 16, 16));
                    if (currentMode == "b2")
                        // 模型在发图外扩框 (28..84) 内写进宽范围失败亮绿块，同时故意在框外 (20..28) 留下溢染像素验证窗外零扫描
                        return (PaintRectOn(input, new BboxMask.Box(20, 20, 72, 72), bSeq2BadNeon),
                            SolidPng(32, 32, bBody), (40, 40, 32, 32));
                    seq3ObservedInput = input;
                    return (PaintRectOn(input, new BboxMask.Box(40, 40, 32, 32), bSeq1Green),
                        SolidPng(32, 32, bBody), (40, 40, 32, 32));
                },
                RemoveCropOf = _ => currentMode == "b2" ? (28, 28, 56, 56) : null,
            };

            var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            SeedRemoveSplitTemplate(dir);
            app.Providers.Register(new CustomGenerateStub(origPng));
            app.Providers.Register(stub);
            ApplyProvidersWithEdit(app);
            const string screenId = "scr_rollback_undo";
            app.Db.CreateScreen(screenId, "快照回滚", DateTime.UtcNow.ToString("o"));

            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            await new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId }
                .ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
                {
                    layout = new
                    {
                        width = 128, height = 128,
                        summary = new { caption = "测试界面。" },
                        items = new object[] { new { label = "object", caption = "b", rect = new { x = 44, y = 44, w = 24, h = 24 } } },
                    },
                }));
            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            await app.Tasks.WaitForCompletionAsync(JsonOf(gen).GetProperty("taskId").GetString()!, TimeSpan.FromSeconds(60));
            var start = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试" }));
            var jobId = JsonOf(start).GetProperty("jobId").GetString()!;
            await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[]
                {
                    new { name = "元素B", category = "ui", bbox = new { x = 44, y = 44, w = 24, h = 24 } },
                    new { name = "元素C", category = "ui", bbox = new { x = 4, y = 4, w = 16, h = 16 } },
                },
            }));
            ApplyProvidersWithEdit(app);

            // 1) B seq1 采纳
            currentMode = "b1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "B" }))).Status);
            var tB1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tB1, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1")).Status);

            // 2) C seq1 采纳（左上角变紫）
            currentMode = "c1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e02",
                JsonSerializer.Serialize(new { prompt = "C" }))).Status);
            var tC1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tC1, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=1")).Status);

            // 3) B seq2（宽范围失败亮绿块）重抠并采纳
            currentMode = "b2";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "B" }))).Status);
            var tB2 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tB2, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=2")).Status);

            var jobAfterB2 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            var bgAfterB2 = jobAfterB2.Elements[0].Accepted!.AfterBackgroundVariantId!;
            // 1) 发图外扩框 (28,28,56x56) 以外零扫描/零污染：(24,24) 框外溢染绝不进入底图；
            Assert.Equal(gray, LoadPixelByVariant(app, bgAfterB2, 24, 24));
            // 2) 发图外扩框以内完整贴回（哪怕距抠图 (40..72) 超过 10px，(30,30) 与 (34,34) 均按 RemoveCropRect 如实写入，不受抠图 alpha 截断）；
            Assert.Equal(bSeq2BadNeon, LoadPixelByVariant(app, bgAfterB2, 30, 30));
            Assert.Equal(bSeq2BadNeon, LoadPixelByVariant(app, bgAfterB2, 34, 34));
            Assert.Equal(cPurple, LoadPixelByVariant(app, bgAfterB2, 8, 8));       // C 保留

            // 4) 回采 B seq1：seq2 宽范围外圈 (30,30)/(34,34) 必须彻底回滚成灰底（零亮绿残留），B 中心回 seq1 绿，C 仍为紫！
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1")).Status);
            var jobAfterBack = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            var bgBack = jobAfterBack.Elements[0].Accepted!.AfterBackgroundVariantId!;
            Assert.Equal(1, jobAfterBack.Elements[0].Accepted!.Seq);
            Assert.Equal(bSeq1Green, LoadPixelByVariant(app, bgBack, 56, 56));
            Assert.Equal(gray, LoadPixelByVariant(app, bgBack, 30, 30));    // 距抠图 10px 外圈亮绿也彻底清除，恢复成灰底
            Assert.Equal(gray, LoadPixelByVariant(app, bgBack, 34, 34));    // 范围内亮绿彻底清除，恢复成灰底
            Assert.Equal(cPurple, LoadPixelByVariant(app, bgBack, 8, 8));   // C 区域毫发无损

            // 5) 第三次重抠 B（seq3）：Accepted.Before 未被上次采纳后的无 B 底图覆盖，输入里 B 本体（红）仍在！
            currentMode = "b3";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "B" }))).Status);
            var tB3 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tB3, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.NotNull(seq3ObservedInput);
            using var in3Bmp = SKBitmap.Decode(seq3ObservedInput!)!;
            Assert.Equal(bBody, in3Bmp.GetPixel(56, 56));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（问题 1 + 问题 3 拆路径后锁死）：
    /// 1. 远端离散元素不相干：采纳左上角 C → 局部编辑把 C 修干净（淡黄）→ 采纳右下角远端元素 B，
    ///    左上角 C 的局部编辑不得被领域保护回滚回旧快照，且 B 的 Accepted.Rect 不得被左上角撑大；
    /// 2. 替换自己绝不拦截：在 B 区域内局部编辑修补过中间一块 → 重抠 B 产出整块干净蓝底并采纳，
    ///    B 区域（含中间曾被局部编辑改过的部分）必须整块换成干净蓝底，不留旧补丁；左上角 C 仍毫发无损。
    /// </summary>
    [Fact]
    public async Task AdoptIsolation_RemoteLocalEditSurvives_AndRecutReplacesOwnLocalPatch()
    {
        var dir = TempDir();
        try
        {
            var gray = new SKColor(90, 90, 90, 255);
            var cBody = new SKColor(230, 210, 40, 255);
            var bBody = new SKColor(220, 40, 40, 255);
            var cOldDirty = new SKColor(150, 70, 170, 255);
            var cFixedByEdit = new SKColor(245, 240, 200, 255);
            var bV1Dirty = new SKColor(80, 130, 90, 255);
            var bMidLocalPatch = new SKColor(195, 165, 90, 255);
            var bV2CleanBlue = new SKColor(65, 135, 215, 255);

            // 原图：灰底 + 左上角 C(8,8,20x20) + 右下角 B(80,80,32x32)
            var origPng = PaintRectOn(
                PaintRectOn(SolidPng(128, 128, gray), new BboxMask.Box(8, 8, 20, 20), cBody),
                new BboxMask.Box(80, 80, 32, 32), bBody);

            var mode = "c1";
            var stub = new ScriptedSplitStub
            {
                Handler = req =>
                {
                    var input = req.Refs[0];
                    return mode switch
                    {
                        "c1" => (PaintRectOn(input, new BboxMask.Box(4, 4, 28, 28), cOldDirty),
                            SolidPng(20, 20, cBody), (8, 8, 20, 20)),
                        "edit_c" => (PaintRectOn(input, new BboxMask.Box(8, 8, 20, 20), cFixedByEdit), null, null),
                        "b1" => (PaintRectOn(input, new BboxMask.Box(76, 76, 40, 40), bV1Dirty),
                            SolidPng(32, 32, bBody), (80, 80, 32, 32)),
                        "edit_b" => (PaintRectOn(input, new BboxMask.Box(88, 88, 16, 16), bMidLocalPatch), null, null),
                        _ => (PaintRectOn(input, new BboxMask.Box(76, 76, 40, 40), bV2CleanBlue),
                            SolidPng(32, 32, bBody), (80, 80, 32, 32)),
                    };
                },
            };

            var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            SeedRemoveSplitTemplate(dir);
            app.Providers.Register(new CustomGenerateStub(origPng));
            app.Providers.Register(stub);
            ApplyProvidersWithEdit(app);
            const string screenId = "scr_adopt_locality";
            app.Db.CreateScreen(screenId, "采纳局部性与替换自己", DateTime.UtcNow.ToString("o"));

            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            await new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId }
                .ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
                {
                    layout = new
                    {
                        width = 128, height = 128,
                        summary = new { caption = "测试界面。" },
                        items = new object[] { new { label = "object", caption = "b", rect = new { x = 80, y = 80, w = 32, h = 32 } } },
                    },
                }));
            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            await app.Tasks.WaitForCompletionAsync(JsonOf(gen).GetProperty("taskId").GetString()!, TimeSpan.FromSeconds(60));
            var start = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试" }));
            var jobId = JsonOf(start).GetProperty("jobId").GetString()!;
            await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[]
                {
                    new { name = "左上角C", category = "ui", bbox = new { x = 8, y = 8, w = 20, h = 20 } },
                    new { name = "右下角B", category = "ui", bbox = new { x = 80, y = 80, w = 32, h = 32 } },
                },
            }));
            ApplyProvidersWithEdit(app);
            var svc = UiSplitRuntime.Service(app);

            // 1) 采纳左上角 C
            mode = "c1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "C" }))).Status);
            var tC1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            await app.Tasks.WaitForCompletionAsync(tC1, TimeSpan.FromSeconds(60));
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1")).Status);

            // 2) 局部编辑修干净左上角 C
            mode = "edit_c";
            var editC = svc.Edit(svc.Resolve(screenId, jobId), null, UiSplitBbox.From(8, 8, 20, 20), null, null, null, "user");
            await app.Tasks.WaitForCompletionAsync(editC.TaskId, TimeSpan.FromSeconds(60));
            svc.Apply(svc.Resolve(screenId, jobId), null, editC.TaskId, null, "user");

            // 3) 首次采纳远端右下角 B：左上角 C 的局部编辑必须完好无损，且 B 的 Rect 不得被左上角撑大！
            mode = "b1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e02",
                JsonSerializer.Serialize(new { prompt = "B" }))).Status);
            var tB1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Attempts.Last().TaskId!;
            await app.Tasks.WaitForCompletionAsync(tB1, TimeSpan.FromSeconds(60));
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=1")).Status);

            var jobAfterB1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            var bgAfterB1 = jobAfterB1.Elements[1].Accepted!.AfterBackgroundVariantId!;
            Assert.Equal(cFixedByEdit, LoadPixelByVariant(app, bgAfterB1, 16, 16)); // 左上角修好的底图没有复活回 cOldDirty！
            Assert.True(jobAfterB1.Elements[1].Accepted!.Rect!.X >= 76, "B 的改动框不应被远端左上角撑大");

            // 4) 在 B 中间局部修补了一块（发黄）
            mode = "edit_b";
            var editB = svc.Edit(svc.Resolve(screenId, jobId), null, UiSplitBbox.From(88, 88, 16, 16), null, null, null, "user");
            await app.Tasks.WaitForCompletionAsync(editB.TaskId, TimeSpan.FromSeconds(60));
            var afterEditB = svc.Apply(svc.Resolve(screenId, jobId), null, editB.TaskId, null, "user");
            Assert.Equal(bMidLocalPatch, LoadPixelByVariant(app, afterEditB.BackgroundVariantId!, 96, 96));

            // 5) 重抠 B 产出整块干净蓝底并采纳：必须整块换成干净蓝底（中间旧补丁彻底替换掉），且左上角 C 仍保持修好状态！
            mode = "b2";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e02",
                JsonSerializer.Serialize(new { prompt = "B" }))).Status);
            var tB2 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Attempts.Last().TaskId!;
            await app.Tasks.WaitForCompletionAsync(tB2, TimeSpan.FromSeconds(60));
            var applyB2 = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=2");
            Assert.True(applyB2.Status == 200, "重抠替换采纳应当成功: " + applyB2.BodyText);

            var jobAfterB2 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            var bgAfterB2 = jobAfterB2.Elements[1].Accepted!.AfterBackgroundVariantId!;
            Assert.Equal(bV2CleanBlue, LoadPixelByVariant(app, bgAfterB2, 82, 82)); // B 外圈换蓝
            Assert.Equal(bV2CleanBlue, LoadPixelByVariant(app, bgAfterB2, 96, 96)); // B 中间曾局部修补过的像素也完整换蓝，不留旧膏药！
            Assert.Equal(cFixedByEdit, LoadPixelByVariant(app, bgAfterB2, 16, 16)); // 左上角 C 的局部编辑依然毫发无损！
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（用户真实截图场景：先采上层高清艺术字，再采下层卡片底板）：
    /// 1. 上层「召唤艺术字」（落位框 24x16、高清智能图层像素 240x160）先采纳，底图露出紫色卡片底板；
    /// 2. 下层「召唤卡片底板」（16,16,80x48）后采纳，将整块紫色底板移干净露出灰背景；
    /// 3. 绝不因智能图层像素尺寸 ≠ 画布落位尺寸报错，且下层底板采纳后整块清空，正中央绝不被上层字旧快照反盖回紫色底板。
    /// </summary>
    [Fact]
    public async Task NestedStack_AdoptUpscaledTopArtText_ThenAdoptBottomCard_ClearsCardCompletely()
    {
        var dir = TempDir();
        try
        {
            var bgGray = new SKColor(50, 55, 70, 255);
            var cardPurple = new SKColor(110, 65, 165, 255);
            var textGold = new SKColor(245, 215, 95, 255);

            // 原图：灰底 + 紫色卡片底板 (16,16,80x48) + 压在上面的金色艺术字 (44,32,24x16)
            var origPng = PaintRectOn(
                PaintRectOn(SolidPng(128, 128, bgGray), new BboxMask.Box(16, 16, 80, 48), cardPurple),
                new BboxMask.Box(44, 32, 24, 16), textGold);

            var mode = "text";
            var stub = new ScriptedSplitStub
            {
                Handler = req =>
                {
                    var input = req.Refs[0];
                    if (mode == "text")
                        // 艺术字高清放大采样产物 240x160，画布落位框 24x16；移除后露出紫色卡片底板
                        return (PaintRectOn(input, new BboxMask.Box(40, 28, 32, 24), cardPurple),
                            SolidPng(240, 160, textGold), (44, 32, 24, 16));
                    // 卡片底板移除后露出干净灰背景
                    return (PaintRectOn(input, new BboxMask.Box(12, 12, 88, 56), bgGray),
                        SolidPng(240, 144, cardPurple), (16, 16, 80, 48));
                },
            };

            var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });
            SeedRemoveSplitTemplate(dir);
            app.Providers.Register(new CustomGenerateStub(origPng));
            app.Providers.Register(stub);
            ApplyProvidersWithEdit(app);
            const string screenId = "scr_nested_stack";
            app.Db.CreateScreen(screenId, "叠层顺序拆图", DateTime.UtcNow.ToString("o"));

            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            await new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId }
                .ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
                {
                    layout = new
                    {
                        width = 128, height = 128,
                        summary = new { caption = "卡片按钮。" },
                        items = new object[] { new { label = "object", caption = "card", rect = new { x = 16, y = 16, w = 80, h = 48 } } },
                    },
                }));
            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            await app.Tasks.WaitForCompletionAsync(JsonOf(gen).GetProperty("taskId").GetString()!, TimeSpan.FromSeconds(60));
            var start = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试" }));
            var jobId = JsonOf(start).GetProperty("jobId").GetString()!;
            await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[]
                {
                    new { name = "召唤艺术字", category = "art_text", text = "召唤", z = 30, bbox = new { x = 44, y = 32, w = 24, h = 16 } },
                    new { name = "召唤卡片底板", category = "ui", z = 10, bbox = new { x = 16, y = 16, w = 80, h = 48 } },
                },
            }));
            ApplyProvidersWithEdit(app);

            // 1) 先采纳上层艺术字（240x160 高清产物落在 24x16 框）
            mode = "text";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "召唤艺术字" }))).Status);
            var t1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            await app.Tasks.WaitForCompletionAsync(t1, TimeSpan.FromSeconds(60));
            var applyText = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1");
            Assert.True(applyText.Status == 200, "上层艺术字采纳应成功: " + applyText.BodyText);

            // 2) 再采纳下层卡片底板：不得报错、且整块紫色底板（含原本艺术字下方中心）必须清空为灰背景
            mode = "card";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e02",
                JsonSerializer.Serialize(new { prompt = "召唤卡片底板" }))).Status);
            var t2 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Attempts.Last().TaskId!;
            await app.Tasks.WaitForCompletionAsync(t2, TimeSpan.FromSeconds(60));
            var applyCard = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=1");
            Assert.True(applyCard.Status == 200, "下层卡片底板采纳应成功: " + applyCard.BodyText);

            var jobAfter = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            var finalBg = jobAfter.Elements[1].Accepted!.AfterBackgroundVariantId!;
            Assert.Equal(bgGray, LoadPixelByVariant(app, finalBg, 24, 24)); // 卡片边缘清空
            Assert.Equal(bgGray, LoadPixelByVariant(app, finalBg, 56, 40)); // 艺术字正下方中心也彻底清空，绝不反盖回紫色底板！
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（消除 1x1 实心麻子点）：threeWay=false 软轮廓贴回时，移除链羽化外沿 1~3 级微弱渐变色差
    /// 必须平滑保留，不得被「色差 <= 3」0/1 硬开关剁成实心麻子；同时仅当存在 >3 级真实改动时计入 Changed 框。
    /// </summary>
    [Fact]
    public void PasteChanged_SoftContourMode_PreservesSubThresholdFeatherWithoutSpeckles()
    {
        var input = SolidPng(16, 16, new SKColor(100, 100, 100, 255));
        using var outBmp = SKBitmap.Decode(input)!;
        // 模拟平滑羽化过渡带：x=2..7 相对原图 100 依次递增 1, 2, 3, 4, 10, 20
        outBmp.SetPixel(2, 8, new SKColor(101, 100, 100, 255));
        outBmp.SetPixel(3, 8, new SKColor(102, 100, 100, 255));
        outBmp.SetPixel(4, 8, new SKColor(103, 100, 100, 255));
        outBmp.SetPixel(5, 8, new SKColor(104, 100, 100, 255));
        outBmp.SetPixel(6, 8, new SKColor(110, 100, 100, 255));
        outBmp.SetPixel(7, 8, new SKColor(120, 100, 100, 255));
        using var outImg = SKImage.FromBitmap(outBmp);
        var output = outImg.Encode(SKEncodedImageFormat.Png, 100)!.ToArray();

        var pasted = BackgroundPatch.PasteChanged(input, input, output,
            new BboxMask.Box(0, 0, 16, 16), static (_, _) => 1.0, threeWay: false);
        using var res = SKBitmap.Decode(pasted.Image)!;

        // 1, 2, 3 级微弱过渡全部顺滑写入（旧逻辑 <=3 跳过导致 100,100,100,104 阶跃麻子）
        Assert.Equal(101, res.GetPixel(2, 8).Red);
        Assert.Equal(102, res.GetPixel(3, 8).Red);
        Assert.Equal(103, res.GetPixel(4, 8).Red);
        Assert.Equal(104, res.GetPixel(5, 8).Red);
        Assert.Equal(110, res.GetPixel(6, 8).Red);
        Assert.Equal(120, res.GetPixel(7, 8).Red);
        Assert.NotNull(pasted.Changed);
        Assert.Equal(5, pasted.Changed!.Value.X); // Changed 框仍只计 >3 真实可见改动
    }

    static async Task<(StudioApp App, string JobId)> StartScriptedJobAsync(
        string dir, string screenId, string title, byte[] origPng, ScriptedSplitStub stub, object[] planItems)
    {
        var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
        var app = new StudioApp(db, new Options { Root = dir });
        SeedRemoveSplitTemplate(dir);
        app.Providers.Register(new CustomGenerateStub(origPng));
        app.Providers.Register(stub);
        ApplyProvidersWithEdit(app);
        app.Db.CreateScreen(screenId, title, DateTime.UtcNow.ToString("o"));

        await Send(app.Router, "POST", "/api/ui-split/canvasSize",
            JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
        await new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId }
            .ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
            {
                layout = new
                {
                    width = 128, height = 128,
                    summary = new { caption = "测试界面。" },
                    items = new object[] { new { label = "object", caption = "item", rect = new { x = 20, y = 40, w = 24, h = 24 } } },
                },
            }));
        var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
        await app.Tasks.WaitForCompletionAsync(JsonOf(gen).GetProperty("taskId").GetString()!, TimeSpan.FromSeconds(60));
        var start = await Send(app.Router, "POST", "/api/ui-split/start",
            JsonSerializer.Serialize(new { screenId, costConfirmation = "测试" }));
        Assert.Equal(200, start.Status);
        var jobId = JsonOf(start).GetProperty("jobId").GetString()!;
        var plan = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}",
            JsonSerializer.Serialize(new { add = planItems }));
        Assert.Equal(200, plan.Status);
        ApplyProvidersWithEdit(app);
        return (app, jobId);
    }

    /// <summary>
    /// 回归（相邻重抠护背景）：相邻元素 A(20..44) 与 B(48..72) 间距仅 4px（落在 A 移除外扩框 RemoveMask 内）。
    /// 先后采纳 A、B 后重抠 A（A 重抠输入为 A.Accepted.Before，尚含未移除的 B 本体，且本次移除输出在 RemoveCropRect 内故意向 B 溢染）；
    /// 再采纳 A 时：A 本体更新为新移除色，同时 B 的当前干净工作背景受 ProtectWorkingBackground 保护不被溢染或反盖回 B 原本体。
    /// </summary>
    [Fact]
    public async Task AdjacentRecut_ProtectsNeighborWorkingBackground()
    {
        var dir = TempDir();
        try
        {
            var gray = new SKColor(90, 90, 90, 255);
            var aBody = new SKColor(220, 40, 40, 255);
            var bBody = new SKColor(40, 180, 220, 255);
            var aCleanV1 = new SKColor(40, 160, 60, 255);
            var bClean = new SKColor(140, 80, 200, 255);
            var aCleanV2Spill = new SKColor(30, 100, 230, 255);

            var origPng = PaintRectOn(
                PaintRectOn(SolidPng(128, 128, gray), new BboxMask.Box(20, 40, 24, 24), aBody),
                new BboxMask.Box(48, 40, 24, 24), bBody);

            var mode = "a1";
            var stub = new ScriptedSplitStub
            {
                Handler = req =>
                {
                    var input = req.Refs[0];
                    return mode switch
                    {
                        "a1" => (PaintRectOn(input, new BboxMask.Box(16, 36, 32, 32), aCleanV1),
                            SolidPng(24, 24, aBody), (20, 40, 24, 24)),
                        "b1" => (PaintRectOn(input, new BboxMask.Box(44, 36, 32, 32), bClean),
                            SolidPng(24, 24, bBody), (48, 40, 24, 24)),
                        // A 重抠移除框覆盖 x=16..56，故意溢染进相邻 B(48..72) 的左侧 8px
                        _ => (PaintRectOn(input, new BboxMask.Box(16, 36, 40, 32), aCleanV2Spill),
                            SolidPng(24, 24, aBody), (20, 40, 24, 24)),
                    };
                },
                RemoveCropOf = _ => mode == "a2" ? (16, 36, 40, 32) : null,
            };

            const string screenId = "scr_adj_recut_protect";
            var (app, jobId) = await StartScriptedJobAsync(dir, screenId, "相邻重抠护背景", origPng, stub, new object[]
            {
                new { name = "左侧元素A", category = "ui", bbox = new { x = 20, y = 40, w = 24, h = 24 } },
                new { name = "右侧元素B", category = "ui", bbox = new { x = 48, y = 40, w = 24, h = 24 } },
            });

            // 1) 采纳 A
            mode = "a1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "A" }))).Status);
            var tA1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tA1, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1")).Status);

            // 2) 采纳相邻 B
            mode = "b1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e02",
                JsonSerializer.Serialize(new { prompt = "B" }))).Status);
            var tB1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tB1, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=1")).Status);

            // 3) 重抠 A 并采纳
            mode = "a2";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "A重抠" }))).Status);
            var tA2 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tA2, TimeSpan.FromSeconds(60)))!.Record?.Status);
            var applyA2 = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=2");
            Assert.True(applyA2.Status == 200, "相邻重抠采纳应成功: " + applyA2.BodyText);

            var finalBg = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Accepted!.AfterBackgroundVariantId!;
            Assert.Equal(aCleanV2Spill, LoadPixelByVariant(app, finalBg, 32, 52)); // A 本体更新为新移除色
            Assert.Equal(bClean, LoadPixelByVariant(app, finalBg, 49, 52));        // B 邻接边缘受领域保护，保持 bClean（不被 A 溢染也不变回 bBody）
            Assert.Equal(bClean, LoadPixelByVariant(app, finalBg, 60, 52));        // B 中心完好
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（并发相邻采纳护背景）：相邻元素 A(20..44) 与 B(48..72) 从同一份初始底图并发提交抠图，
    /// 两者均完成后先后采纳 A 再采纳 B；B 的移除外扩框覆盖到 A 右侧边缘并故意溢染，
    /// 采纳 B 时必须守住已采纳 A 的工作背景，绝不把 A 右缘污染成 B 的移除色或回写回 A 原本体。
    /// </summary>
    [Fact]
    public async Task ConcurrentAdjacentAdopt_ProtectsFirstAdoptedWorkingBackground()
    {
        var dir = TempDir();
        try
        {
            var gray = new SKColor(90, 90, 90, 255);
            var aBody = new SKColor(220, 40, 40, 255);
            var bBody = new SKColor(40, 180, 220, 255);
            var aClean = new SKColor(40, 170, 70, 255);
            var bCleanSpill = new SKColor(170, 90, 210, 255);

            var origPng = PaintRectOn(
                PaintRectOn(SolidPng(128, 128, gray), new BboxMask.Box(20, 40, 24, 24), aBody),
                new BboxMask.Box(48, 40, 24, 24), bBody);

            var stub = new ScriptedSplitStub
            {
                Handler = req =>
                {
                    var input = req.Refs[0];
                    if (req.CutoutPrompt == "A")
                        return (PaintRectOn(input, new BboxMask.Box(16, 36, 32, 32), aClean),
                            SolidPng(24, 24, aBody), (20, 40, 24, 24));
                    // B 移除输出覆盖 x=40..76，溢染进 A(20..44) 右侧 4px
                    return (PaintRectOn(input, new BboxMask.Box(40, 36, 36, 32), bCleanSpill),
                        SolidPng(24, 24, bBody), (48, 40, 24, 24));
                },
                RemoveCropOf = req => req.CutoutPrompt == "B" ? (40, 36, 36, 32) : null,
            };

            const string screenId = "scr_concurrent_adj_protect";
            var (app, jobId) = await StartScriptedJobAsync(dir, screenId, "并发相邻采纳护背景", origPng, stub, new object[]
            {
                new { name = "并发A", category = "ui", bbox = new { x = 20, y = 40, w = 24, h = 24 } },
                new { name = "并发B", category = "ui", bbox = new { x = 48, y = 40, w = 24, h = 24 } },
            });

            // 同一批并发提交 A、B（两者尚未采纳，共享同一初始底图）
            var svc = UiSplitRuntime.Service(app);
            var subs = svc.Extract(svc.Resolve(screenId, jobId), new[]
            {
                new UiSplitService.ExtractItem("e01", "A"),
                new UiSplitService.ExtractItem("e02", "B"),
            }, actor: "user");
            Assert.Equal(2, subs.Count);
            Assert.Equal(subs[0].BackgroundVariantId, subs[1].BackgroundVariantId);

            await Task.WhenAll(
                app.Tasks.WaitForCompletionAsync(subs[0].TaskId, TimeSpan.FromSeconds(60)),
                app.Tasks.WaitForCompletionAsync(subs[1].TaskId, TimeSpan.FromSeconds(60)));

            // 先采纳 A，再采纳同批并发的 B
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1")).Status);
            var applyB = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=1");
            Assert.True(applyB.Status == 200, "并发相邻采纳 B 应成功: " + applyB.BodyText);

            var finalBg = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Accepted!.AfterBackgroundVariantId!;
            Assert.Equal(bCleanSpill, LoadPixelByVariant(app, finalBg, 60, 52)); // B 本体清空为 bCleanSpill
            Assert.Equal(aClean, LoadPixelByVariant(app, finalBg, 42, 52));      // A 右缘虽在 B 的移除外扩框内，仍被保护为 aClean
            Assert.Equal(aClean, LoadPixelByVariant(app, finalBg, 32, 52));      // A 中心完好
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（相邻局部编辑护当前背景）：采纳 A 后对 A 区域做局部编辑修成最新干净底色，再采纳紧邻元素 B（B 移除输出溢染到 A 右缘）；
    /// ProtectWorkingBackground 必须保住「当前工作背景图层」里的局部编辑成品色，绝不滚回 A 当年采纳时的旧快照色，也不被 B 溢染覆盖。
    /// </summary>
    [Fact]
    public async Task AdjacentLocalEdit_SurvivesNeighborAdoption_ProtectsCurrentBackground()
    {
        var dir = TempDir();
        try
        {
            var gray = new SKColor(90, 90, 90, 255);
            var aBody = new SKColor(220, 40, 40, 255);
            var bBody = new SKColor(40, 180, 220, 255);
            var aOldDirty = new SKColor(140, 110, 80, 255);
            var aLocalFixed = new SKColor(240, 235, 190, 255);
            var bCleanSpill = new SKColor(70, 130, 210, 255);

            var origPng = PaintRectOn(
                PaintRectOn(SolidPng(128, 128, gray), new BboxMask.Box(20, 40, 24, 24), aBody),
                new BboxMask.Box(48, 40, 24, 24), bBody);

            var mode = "a1";
            var stub = new ScriptedSplitStub
            {
                Handler = req =>
                {
                    var input = req.Refs[0];
                    return mode switch
                    {
                        "a1" => (PaintRectOn(input, new BboxMask.Box(16, 36, 32, 32), aOldDirty),
                            SolidPng(24, 24, aBody), (20, 40, 24, 24)),
                        "edit_a" => (PaintRectOn(input, new BboxMask.Box(20, 40, 24, 24), aLocalFixed), null, null),
                        // 相邻 B 的移除输出覆盖 x=40..76，溢染进 A 右侧边缘 4px
                        _ => (PaintRectOn(input, new BboxMask.Box(40, 36, 36, 32), bCleanSpill),
                            SolidPng(24, 24, bBody), (48, 40, 24, 24)),
                    };
                },
                RemoveCropOf = _ => mode == "b1" ? (40, 36, 36, 32) : null,
            };

            const string screenId = "scr_adj_local_edit_protect";
            var (app, jobId) = await StartScriptedJobAsync(dir, screenId, "相邻局部编辑护当前背景", origPng, stub, new object[]
            {
                new { name = "已修A", category = "ui", bbox = new { x = 20, y = 40, w = 24, h = 24 } },
                new { name = "相邻B", category = "ui", bbox = new { x = 48, y = 40, w = 24, h = 24 } },
            });
            var svc = UiSplitRuntime.Service(app);

            // 1) 采纳 A（得到旧脏色 aOldDirty）
            mode = "a1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "A" }))).Status);
            var tA = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tA, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1")).Status);

            // 2) 局部编辑把 A 区域修成最新干净底色 aLocalFixed
            mode = "edit_a";
            var editSub = svc.Edit(svc.Resolve(screenId, jobId), null, UiSplitBbox.From(20, 40, 24, 24), null, null, null, "user");
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(editSub.TaskId, TimeSpan.FromSeconds(60)))!.Record?.Status);
            var editApplied = svc.Apply(svc.Resolve(screenId, jobId), null, editSub.TaskId, null, "user");
            Assert.Equal(aLocalFixed, LoadPixelByVariant(app, editApplied.BackgroundVariantId!, 42, 52));

            // 3) 采纳紧邻 B（移除结果溢染进 A 右缘）
            mode = "b1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e02",
                JsonSerializer.Serialize(new { prompt = "B" }))).Status);
            var tB = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(tB, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=1")).Status);

            var finalBg = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Accepted!.AfterBackgroundVariantId!;
            Assert.Equal(bCleanSpill, LoadPixelByVariant(app, finalBg, 60, 52)); // B 本体贴回干净
            Assert.Equal(aLocalFixed, LoadPixelByVariant(app, finalBg, 42, 52)); // A 右缘保住当前局部编辑底色（非 aOldDirty，非 bCleanSpill）
            Assert.Equal(aLocalFixed, LoadPixelByVariant(app, finalBg, 32, 52)); // A 中心完好
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（单调灰度膨胀）：DilateAlphaGrayscale 做 8 邻域灰度最大值膨胀，
    /// 半透明柔边向外严格单调递减到 0，绝不二值化成 255 实心硬圈，且不修改原输入数组。
    /// </summary>
    [Fact]
    public void DilateAlphaGrayscale_ExpandsMonotonicallyWithoutHardRing()
    {
        const int w = 11, h = 5;
        var src = new byte[w * h];
        // 中间行 y=2 放置从中心向外平滑衰减的 alpha 梯度：255 -> 180 -> 90 -> 30 -> 0 -> 0
        src[2 * w + 5] = 255;
        src[2 * w + 6] = 180;
        src[2 * w + 7] = 90;
        src[2 * w + 8] = 30;

        var copy0 = BackgroundPatch.DilateAlphaGrayscale(src, w, h, growPx: 0);
        Assert.Equal(src, copy0);
        Assert.NotSame(src, copy0);

        var d1 = BackgroundPatch.DilateAlphaGrayscale(src, w, h, growPx: 1);
        // 中心行向右推出 1px，保留灰阶梯度而非拉成 255 硬圈
        Assert.Equal(255, d1[2 * w + 5]);
        Assert.Equal(255, d1[2 * w + 6]);
        Assert.Equal(180, d1[2 * w + 7]);
        Assert.Equal(90, d1[2 * w + 8]);
        Assert.Equal(30, d1[2 * w + 9]);
        Assert.Equal(0, d1[2 * w + 10]);
        for (var x = 5; x < w - 1; x++)
            Assert.True(d1[2 * w + x] >= d1[2 * w + x + 1], $"x={x} 外扩后应严格单调非增");

        // 纵向 8 邻域膨胀到 y=1 / y=3，而 y=0 / y=4 仍为 0
        Assert.Equal(180, d1[1 * w + 7]);
        Assert.Equal(90, d1[1 * w + 8]);
        Assert.Equal(30, d1[1 * w + 9]);
        Assert.Equal(0, d1[1 * w + 10]);
        Assert.Equal(0, d1[0 * w + 5]);
        Assert.Equal(0, d1[4 * w + 5]);

        // 二阶膨胀（growPx=2）继续单调向外推 1px
        var d2 = BackgroundPatch.DilateAlphaGrayscale(src, w, h, growPx: 2);
        Assert.Equal(255, d2[2 * w + 7]);
        Assert.Equal(180, d2[2 * w + 8]);
        Assert.Equal(90, d2[2 * w + 9]);
        Assert.Equal(30, d2[2 * w + 10]);
        Assert.Equal(255, src[2 * w + 5]); // 原数组未被就地改写
        Assert.Equal(0, src[2 * w + 9]);
    }

    /// <summary>
    /// 回归（下层已采纳元素普通重抠不走重建链）：上层艺术字(z=30)与下层底板(z=10)重叠且均已采纳后，
    /// 不传 rebuildRemovals 普通重抠下层底板时必须直接放行、不建 UiSplitRebuild 重建链，
    /// 直接拿该下层元素的 Accepted.Before（已无上层艺术字、保留底板本体）重跑并顺利贴回。
    /// </summary>
    [Fact]
    public async Task LowerApprovedElement_NormalRecut_DoesNotTriggerRebuildChain()
    {
        var dir = TempDir();
        try
        {
            var bgGray = new SKColor(50, 55, 70, 255);
            var cardPurple = new SKColor(110, 65, 165, 255);
            var textGold = new SKColor(245, 215, 95, 255);
            var cardRecutClean = new SKColor(45, 120, 145, 255);

            var origPng = PaintRectOn(
                PaintRectOn(SolidPng(128, 128, bgGray), new BboxMask.Box(16, 16, 80, 48), cardPurple),
                new BboxMask.Box(44, 32, 24, 16), textGold);

            var mode = "text";
            byte[]? recutObservedInput = null;
            var stub = new ScriptedSplitStub
            {
                Handler = req =>
                {
                    var input = req.Refs[0];
                    if (mode == "text")
                        return (PaintRectOn(input, new BboxMask.Box(40, 28, 32, 24), cardPurple),
                            SolidPng(24, 16, textGold), (44, 32, 24, 16));
                    if (mode == "card1")
                        return (PaintRectOn(input, new BboxMask.Box(12, 12, 88, 56), bgGray),
                            SolidPng(80, 48, cardPurple), (16, 16, 80, 48));
                    recutObservedInput = input;
                    return (PaintRectOn(input, new BboxMask.Box(12, 12, 88, 56), cardRecutClean),
                        SolidPng(80, 48, cardPurple), (16, 16, 80, 48));
                },
            };

            const string screenId = "scr_lower_normal_recut";
            var (app, jobId) = await StartScriptedJobAsync(dir, screenId, "下层普通重抠不走重建链", origPng, stub, new object[]
            {
                new { name = "上层艺术字", category = "art_text", text = "召唤", z = 30, bbox = new { x = 44, y = 32, w = 24, h = 16 } },
                new { name = "下层卡片底板", category = "ui", z = 10, bbox = new { x = 16, y = 16, w = 80, h = 48 } },
            });

            // 1) 先采纳上层艺术字
            mode = "text";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "召唤艺术字" }))).Status);
            var t1 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(t1, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1")).Status);

            // 2) 再采纳下层卡片底板
            mode = "card1";
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e02",
                JsonSerializer.Serialize(new { prompt = "下层卡片底板" }))).Status);
            var t2 = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(t2, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=1")).Status);

            var cardBeforeVariant = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob()
                .Elements[1].Accepted!.BeforeBackgroundVariantId;
            Assert.False(string.IsNullOrEmpty(cardBeforeVariant));

            // 3) 不传 rebuildRemovals 普通重抠下层卡片底板：必须直接放行、不走智能重建链
            mode = "card_recut";
            var recutRes = await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e02",
                JsonSerializer.Serialize(new { prompt = "下层卡片底板重抠" }));
            Assert.True(recutRes.Status == 200, "下层已采纳元素普通重抠应直接放行不强求 rebuildRemovals: " + recutRes.BodyText);

            var jobAfterSubmit = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            Assert.Empty(jobAfterSubmit.Rebuilds); // 未触发任何智能重建链
            var attempt2 = jobAfterSubmit.Elements[1].Attempts.Last();
            Assert.Equal(2, attempt2.Seq);
            Assert.Equal(cardBeforeVariant, attempt2.SourceVariantId); // 直接复用 Accepted.Before

            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(attempt2.TaskId!, TimeSpan.FromSeconds(60)))!.Record?.Status);
            Assert.NotNull(recutObservedInput);
            using (var observedBmp = SKBitmap.Decode(recutObservedInput!)!)
            {
                // 输入画面里上层金色字早已移除，露出完整紫色底板（而非从含字的 origPng 重建）
                Assert.Equal(cardPurple, observedBmp.GetPixel(56, 40));
                Assert.Equal(cardPurple, observedBmp.GetPixel(24, 24));
            }

            // 4) 采纳重抠结果：下层自身轮廓全量放行，整块底板（含原上层字正下方中心）干净换成新移除色
            var applyRecut = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e02&seq=2");
            Assert.True(applyRecut.Status == 200, "下层普通重抠采纳应成功: " + applyRecut.BodyText);
            var finalBg = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[1].Accepted!.AfterBackgroundVariantId!;
            Assert.Equal(cardRecutClean, LoadPixelByVariant(app, finalBg, 24, 24));
            Assert.Equal(cardRecutClean, LoadPixelByVariant(app, finalBg, 56, 40));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 回归（抠图与移除彻底解耦，只认移除链 RemoveMask，绝不依赖抠图产物 alpha）：
    /// 1. 抠图产物只含中心极小的 16x16 不透明核心（画布 56..72），其余全透明；
    /// 2. 移除链在发图外扩框 RemoveCropRect=(20,20,88x88) 内把整块目标及外围区清回干净背景，
    ///    同时故意在 RemoveCropRect 之外的 (4,4,12x12) 注入洋红漂移噪点；
    /// 3. 采纳后：RemoveCropRect 内距抠图核心 12..34px 的全部改动像素 100% 写回工作底图（diff == 0，不受抠图 alpha 裁切）；
    ///    RemoveCropRect 之外零触碰（(8,8) 仍为干净原底，不被洋红噪点污染）。
    /// </summary>
    [Fact]
    public async Task AdoptRemoveBox_DecoupledFromCutoutAlpha_PastesExactRemoveMask()
    {
        var dir = TempDir();
        try
        {
            var cleanBg = new SKColor(30, 35, 50, 255);
            var outerRegion = new SKColor(210, 170, 90, 255);
            var coreBody = new SKColor(220, 60, 40, 255);
            var outOfBoxDrift = new SKColor(255, 0, 255, 255);

            // 原图：干净深蓝底 + 外围区 (20,20,88x88) + 中心核心 (56,56,16x16)
            var origPng = PaintRectOn(
                PaintRectOn(SolidPng(128, 128, cleanBg), new BboxMask.Box(20, 20, 88, 88), outerRegion),
                new BboxMask.Box(56, 56, 16, 16), coreBody);

            // 抠图产物（落位框 32,32,64x64）：只有中心 16x16（对应画布 56..72）不透明，四周全透明
            byte[] tinyCutoutPng;
            using (var bmp = new SKBitmap(64, 64, SKColorType.Bgra8888, SKAlphaType.Unpremul))
            {
                bmp.Erase(SKColors.Transparent);
                using var canvas = new SKCanvas(bmp);
                canvas.DrawRect(SKRect.Create(24, 24, 16, 16), new SKPaint { Color = coreBody });
                using var img = SKImage.FromBitmap(bmp);
                tinyCutoutPng = img.Encode(SKEncodedImageFormat.Png, 100)!.ToArray();
            }

            // 移除结果：RemoveCropRect=(20,20,88x88) 内完全清干净为 cleanBg，框外 (4,4,12x12) 故意漂移成洋红
            var removalOutput = PaintRectOn(
                PaintRectOn(origPng, new BboxMask.Box(20, 20, 88, 88), cleanBg),
                new BboxMask.Box(4, 4, 12, 12), outOfBoxDrift);

            var stub = new ScriptedSplitStub
            {
                Handler = _ => (removalOutput, tinyCutoutPng, (32, 32, 64, 64)),
                RemoveCropOf = _ => (20, 20, 88, 88),
            };

            const string screenId = "scr_decoupled_remove_mask";
            var (app, jobId) = await StartScriptedJobAsync(dir, screenId, "移除外扩框解耦抠图alpha", origPng, stub, new object[]
            {
                new { name = "目标按钮", category = "ui", bbox = new { x = 36, y = 36, w = 56, h = 56 } },
            });

            Assert.Equal(200, (await Send(app.Router, "POST", $"/api/ui-split/extract?jobId={jobId}&elementId=e01",
                JsonSerializer.Serialize(new { prompt = "按钮核心" }))).Status);
            var taskId = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements[0].Attempts.Last().TaskId!;
            Assert.Equal("done", (await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(60)))!.Record?.Status);

            var apply = await Send(app.Router, "POST", $"/api/ui-split/apply?jobId={jobId}&elementId=e01&seq=1");
            Assert.True(apply.Status == 200, "采纳应成功: " + apply.BodyText);

            var jobAfter = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            var acc = jobAfter.Elements[0].Accepted!;
            var finalBg = acc.AfterBackgroundVariantId!;

            // 1) RemoveMask 内距抠图核心 12px / 16px / 22px / 34px 处全部 100% 写回 cleanBg（diff == 0），完全不受抠图 alpha 截断
            Assert.Equal(cleanBg, LoadPixelByVariant(app, finalBg, 64, 64));  // 核心中心
            Assert.Equal(cleanBg, LoadPixelByVariant(app, finalBg, 44, 64));  // 距核心 12px
            Assert.Equal(cleanBg, LoadPixelByVariant(app, finalBg, 40, 64));  // 距核心 16px
            Assert.Equal(cleanBg, LoadPixelByVariant(app, finalBg, 34, 64));  // 距核心 22px
            Assert.Equal(cleanBg, LoadPixelByVariant(app, finalBg, 22, 64));  // 距核心 34px
            Assert.Equal(cleanBg, LoadPixelByVariant(app, finalBg, 104, 64)); // 右侧距核心 32px

            // 2) RemoveMask 之外零触碰：框外 (8,8) 保持原底 cleanBg，不被洋红漂移噪点污染
            Assert.Equal(cleanBg, LoadPixelByVariant(app, finalBg, 8, 8));

            // 3) 实际改动框严格落在 RemoveCropRect (20,20,88x88) 内
            Assert.Equal(20, acc.Rect!.X);
            Assert.Equal(20, acc.Rect.Y);
            Assert.Equal(88, acc.Rect.W);
            Assert.Equal(88, acc.Rect.H);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 单元测试：RemovePasteBox 唯一解析口径（优先 RemoveCrop* → 同倍率回退 Crop* → 异倍率按 ExpandMask 推导并合并）
    /// 与 BackgroundPatch.UndoPatch 窄窗扫描（窗内撤销、窗外零扫描）。
    /// </summary>
    [Fact]
    public void RemovePasteBox_Resolution_AndUndoPatch_RespectsNarrowWindow()
    {
        var el = new UiSplitElement { Id = "e01", Name = "按钮", Bbox = UiSplitBbox.From(40, 40, 40, 40) };

        // 1) 优先取 rec.RemoveCrop*
        var recWithRemove = new GenerateRecord
        {
            TaskId = "t1",
            CropX = 32, CropY = 32, CropW = 56, CropH = 56,
            RemoveCropX = 10, RemoveCropY = 12, RemoveCropW = 100, RemoveCropH = 96,
        };
        var attemptDefault = new UiSplitAttempt { Seq = 1, MaskGrowPx = 10, FrameAtSubmit = el.Bbox };
        Assert.Equal(new BboxMask.Box(10, 12, 100, 96),
            UiSplitService.RemovePasteBox(el, attemptDefault, recWithRemove, 200, 200));

        // 2) 老任务缺 RemoveCrop* 且外扩倍率未覆盖或与抠图相同 → 直接用 layerBox (= Crop*)
        var recLegacy = new GenerateRecord { TaskId = "t2", CropX = 32, CropY = 32, CropW = 56, CropH = 56 };
        Assert.Equal(new BboxMask.Box(32, 32, 56, 56),
            UiSplitService.RemovePasteBox(el, attemptDefault, recLegacy, 200, 200));

        var attemptSame = new UiSplitAttempt
        {
            Seq = 2, MaskGrowPx = 10, FrameAtSubmit = el.Bbox,
            RemoveCropExpand = 1.3, CutoutCropExpand = 1.3,
        };
        Assert.Equal(new BboxMask.Box(32, 32, 56, 56),
            UiSplitService.RemovePasteBox(el, attemptSame, recLegacy, 200, 200));

        // 3) 老任务缺 RemoveCrop* 但 RemoveCropExpand != CutoutCropExpand → 按 ExpandMask(frameBox.Inflate(growPx)) 推导并与 layerBox 合并
        var attemptWiderRemove = new UiSplitAttempt
        {
            Seq = 3, MaskGrowPx = 10, FrameAtSubmit = el.Bbox,
            RemoveCropExpand = 1.5, CutoutCropExpand = 1.2,
        };
        var expectedEdit = new BboxMask.Box(30, 30, 60, 60); // (40,40,40x40).Inflate(10)
        var expectedExpand = ComfyUiShared.ExpandMask(expectedEdit, 200, 200, 1.5); // e=30 -> (0,0,120x120)
        Assert.Equal(expectedExpand,
            UiSplitService.RemovePasteBox(el, attemptWiderRemove, recLegacy, 200, 200));

        // 4) UndoPatch 带窄窗时只扫描窗内像素，窗外哪怕存在 before!=after 也零触碰
        var gray = new SKColor(90, 90, 90, 255);
        var green = new SKColor(20, 200, 40, 255);
        var before = SolidPng(64, 64, gray);
        var after = PaintRectOn(
            PaintRectOn(before, new BboxMask.Box(4, 4, 8, 8), green),
            new BboxMask.Box(40, 40, 12, 12), green);
        var undone = BackgroundPatch.UndoPatch(after, before, after, window: new BboxMask.Box(38, 38, 16, 16));
        using var outBmp = SKBitmap.Decode(undone.Image)!;
        Assert.Equal(gray, outBmp.GetPixel(46, 46));   // 窗内撤销干净
        Assert.Equal(green, outBmp.GetPixel(8, 8));    // 窗外零扫描、原样保留
        Assert.Equal(new BboxMask.Box(40, 40, 12, 12), undone.Changed);
    }

    /// <summary>
    /// 源码防回流守卫（历史回流记档：80b29fbc 曾删除采纳路径的按抠图 alpha 裁切，
    /// c456f02f 又将其塞回采纳路径，f9eca9b4 延续进 ApplyRemovalToBackground，最终引发真实工程 e18 污染环事故）。
    /// 本测试在源码层永久锁死：UiSplitService.cs 采纳写回背景路径绝不得再出现按抠图 alpha 外扩裁切的引用。
    /// </summary>
    [Fact]
    public void AdoptPath_MustNotUseAlphaReach_AntiRegressionGuard()
    {
        // 不能用 AppContext.BaseDirectory：xunit console 宿主下它是 runner 的 nuget 目录（同 AgentSkillCatalogTest.UiSplitRoot）。
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(UiSplitApproveDualChainTest).Assembly.Location)!);
        string? servicePath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "ui-split", "server", "Core", "UiSplit", "UiSplitService.cs");
            if (File.Exists(candidate))
            {
                servicePath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.False(string.IsNullOrEmpty(servicePath), "未能定位 ui-split/server/Core/UiSplit/UiSplitService.cs");
        var source = File.ReadAllText(servicePath!);
        Assert.Contains("RemovePasteBox", source, StringComparison.Ordinal);
        Assert.DoesNotContain("AlphaReach", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DefaultAdoptAlphaGrowPx", source, StringComparison.Ordinal);
    }

    sealed class CustomGenerateStub(byte[] png) : IImageProvider, IKeylessProvider
    {
        public string Adapter => GenerateAdapter;
        public Task<ImageGenerateResult> GenerateAsync(ImageGenerateRequest request, Provider provider,
            ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
            => Task.FromResult(new ImageGenerateResult { Images = new[] { png } });
    }
}
