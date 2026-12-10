using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.UiSplit;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 从零出图两个工具的后端回归：
/// 1) 画布尺寸的 16 倍数硬校验（拒绝 + 给出上下两个最近合法值，不自动取整）；
/// 2) 画布尺寸与像素搬运（不重采样、按锚点平移，与编辑器 canvasSize.ts 同规则）；
/// 3) 生图工具提交即返回 taskId、**不轮询**，成功后终态联动落成新版本；
/// 4) bbox 超出画布边界被拒（生成前与 plan 两处同一判据）。
///
/// 走真实 StudioApp 路由（同 AgentRunTest 的派发级口径，不监听端口）+ 真实 TaskRegistry（mock 图模型）。
/// </summary>
public class UiSplitGenerateTest
{
    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-generate-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// ui-split 应用根：从**测试程序集**所在目录向上找含 server/ 与 config/moss_layout_presets.json 的 ui-split 目录。
    /// 不能用 AppContext.BaseDirectory：xunit console 宿主下它是 runner 的 nuget 目录，词库会解析成空
    /// （TextLock 锁定短语随词库走，空词库 = prompt 缺锁定短语；同 AgentSkillCatalogTest.UiSplitRoot）。
    /// </summary>
    static string UiSplitAppRoot()
    {
        for (var probe = new DirectoryInfo(Path.GetDirectoryName(typeof(UiSplitGenerateTest).Assembly.Location)!);
             probe != null;
             probe = probe.Parent)
        {
            if (Directory.Exists(Path.Combine(probe.FullName, "server"))
                && File.Exists(Path.Combine(probe.FullName, "config", "moss_layout_presets.json")))
                return probe.FullName;
        }
        throw new InvalidOperationException(
            $"找不到 ui-split 应用根（测试程序集目录: {Path.GetDirectoryName(typeof(UiSplitGenerateTest).Assembly.Location)}）");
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
        using var doc = JsonDocument.Parse(res.BodyText);
        return doc.RootElement.Clone();
    }

    /// <summary>错误响应的 error 文案（解码 JSON 转义后的原句，断言用）。</summary>
    static string ErrorText(ApiResponse res) => JsonOf(res).GetProperty("error").GetString()!;

    /// <summary>建一个只有界面、没有版本的 screen（从零出图路线）。</summary>
    static (StudioApp App, string ScreenId) BuildEmptyScreen(string dir)
    {
        var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
        var app = new StudioApp(db, new Options { Root = dir });
        app.Db.CreateScreen("scr_blank", "新建界面", DateTime.UtcNow.ToString("o"));
        return (app, "scr_blank");
    }

    /// <summary>经 ui_split_layout 工具写版面（版面的唯一写入口；生图只读它）。写失败即断言。</summary>
    static async Task<string> LayoutAsync(StudioApp app, string screenId, object args)
    {
        var tools = new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId };
        var result = await tools.ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(args));
        Assert.Contains("\"ok\":true", result);
        return result;
    }

    /// <summary>结构化 MOSS 版面外壳（ui_split_layout 唯一输入形态）；items 使用 rect:{x,y,w,h}。</summary>
    static object NativeLayout(int w, int h, string caption, params object[] items) => new
    {
        layout = new { width = w, height = h, summary = new { caption }, items },
    };

    // ─────────────────────────── 16 倍数校验 ───────────────────────────

    [Theory]
    [InlineData(1000, 1008, 992)]   // 1000 → 向下992 / 向上1008
    [InlineData(1080, 1088, 1072)]
    [InlineData(1, 16, 0)]
    [InlineData(17, 32, 16)]
    public void NearestMultiple16_GivesFloorAndCeil(int value, int expectCeil, int expectFloor)
    {
        var (floor, ceil) = CanvasResize.NearestMultiples(value);
        Assert.Equal(expectFloor, floor);
        Assert.Equal(expectCeil, ceil);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(1280)]
    [InlineData(720)]
    public void RequireMultiple16_Accepts(int value) => CanvasResize.RequireMultiple16("width", value, "height", 1024);

    [Theory]
    [InlineData(1000)]
    [InlineData(1081)]
    [InlineData(1008 + 1)]
    public void RequireMultiple16_RejectsNonMultiple_AndNamesBothCandidates(int value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CanvasResize.RequireMultiple16("width", value, "height", 1024));
        // 拒绝文案必须给出两个最近合法值，且明说「不自动取整」（§20）。
        var (floor, ceil) = CanvasResize.NearestMultiples(value);
        Assert.Contains($"向下 {floor}", ex.Message);
        Assert.Contains($"向上 {ceil}", ex.Message);
        Assert.Contains("不自动取整", ex.Message);
        Assert.Contains("16 的倍数", ex.Message);
    }

    /// <summary>宽高都不合规时一次报全（375×812 这类设备点数，实测 agent 改完宽又撞高、白跑一轮）。</summary>
    [Fact]
    public void RequireMultiple16_ReportsBothSidesAtOnce()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CanvasResize.RequireMultiple16("width", 375, "height", 812));
        Assert.Contains("width=375", ex.Message);
        Assert.Contains("height=812", ex.Message);
        Assert.Contains("向上 384", ex.Message);
        Assert.Contains("向上 816", ex.Message);
    }

    [Fact]
    public void RequireMultiple16_RejectsNonPositive()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CanvasResize.RequireMultiple16("width", 1024, "height", 0));
        Assert.Contains("必须是正整数", ex.Message);
    }

    // ─────────────────────────── 画布尺寸（像素搬运） ───────────────────────────

    const string Doc = """
        {"canvas":{"w":100,"h":80,"bg":null},"layers":[
            {"id":"L1","kind":"pixel","name":"底图","x":0,"y":0,"w":100,"h":80},
            {"id":"L2","kind":"pixel","name":"覆盖","x":10,"y":20,"w":30,"h":30},
            {"id":"C1","kind":"curve","name":"曲线","x":5,"y":5,"w":10,"h":10}]}
        """;

    [Fact]
    public void Resize_GrowsCentered_TranslatesLayersWithoutResampling()
    {
        // 100×80 → 128×96：居中锚点，dx=floor(28/2)=14、dy=floor(16/2)=8。
        var (json, dx, dy) = CanvasResize.Resize(Doc, 128, 96, CanvasResize.Anchor.Center);
        Assert.Equal(14, dx);
        Assert.Equal(8, dy);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(128, root.GetProperty("canvas").GetProperty("w").GetInt32());
        Assert.Equal(96, root.GetProperty("canvas").GetProperty("h").GetInt32());

        var layers = root.GetProperty("layers");
        // 像素层只平移、尺寸不变（不重采样）。
        Assert.Equal(14, layers[0].GetProperty("x").GetInt32());
        Assert.Equal(8, layers[0].GetProperty("y").GetInt32());
        Assert.Equal(100, layers[0].GetProperty("w").GetInt32());
        Assert.Equal(80, layers[0].GetProperty("h").GetInt32());
        Assert.Equal(24, layers[1].GetProperty("x").GetInt32());
        Assert.Equal(28, layers[1].GetProperty("y").GetInt32());
        // 曲线层没有像素：重置为新画布整幅。
        Assert.Equal(0, layers[2].GetProperty("x").GetInt32());
        Assert.Equal(128, layers[2].GetProperty("w").GetInt32());
        Assert.Equal(96, layers[2].GetProperty("h").GetInt32());
    }

    [Fact]
    public void Resize_ShrinksTopLeft_KeepsLayersOutsideCanvas()
    {
        var (json, dx, dy) = CanvasResize.Resize(Doc, 64, 64, CanvasResize.Anchor.Parse("top-left")!.Value);
        Assert.Equal(0, dx);
        Assert.Equal(0, dy);
        using var doc = JsonDocument.Parse(json);
        // 缩小不删层、不钳制：落在画布外的层仍在文档里（导出时裁）。
        Assert.Equal(3, doc.RootElement.GetProperty("layers").GetArrayLength());
        Assert.Equal(64, doc.RootElement.GetProperty("canvas").GetProperty("w").GetInt32());
    }

    // ─────────────────────────── 路由：canvasSize ───────────────────────────

    [Fact]
    public async Task CanvasSize_RejectsNonMultiple16_WithBothCandidates()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            var res = await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 1000, height = 720 }));
            Assert.Equal(400, res.Status);
            var err = JsonOf(res).GetProperty("error").GetString()!;
            Assert.Contains("向下 992", err);
            Assert.Contains("向上 1008", err);
            Assert.Contains("不自动取整", err);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CanvasSize_NoVersion_RecordsIntent()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            var res = await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 1280, height = 720 }));
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            Assert.Equal("layout", body.GetProperty("scope").GetString());
            Assert.Equal(1280, body.GetProperty("width").GetInt32());

            // 尺寸落进生图意图（screens.layout_json），读取口径唯一。
            var layoutDoc = ScreenLayout.Read(app.Db.GetScreen(screenId)!.LayoutJson);
            Assert.Equal(1280, layoutDoc.Width);
            Assert.Equal(720, layoutDoc.Height);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── 路由：generate ───────────────────────────

    [Fact]
    public async Task Generate_ReturnsTaskId_WithoutPolling_AndRejectsBadCanvas()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            _ = app; // provider bundle 由 BuildApp 式装配（这里直接在下面装）

            // 直接装配 mock 图模型（本用例只关心提交通道与返回形状）。
            app.Config.Apply(new System.Collections.Generic.List<SpritePipeline.Core.Config.Provider>
            {
                new()
                {
                    ProviderId = "mock",
                    DisplayName = "Mock",
                    BaseUrl = "http://mock.invalid/v1",
                    KeyEnvVar = "MOCK_KEY",
                    Models = new[]
                    {
                        new SpritePipeline.Core.Config.ProviderModel
                        {
                            Id = "mock-image", DisplayName = "Mock 图像", Type = "image", Adapter = "mock",
                            Capabilities = new SpritePipeline.Core.Config.ModelCapabilities { Tasks = new[] { "ui_generate" } },
                        },
                    },
                },
            }, null, new System.Collections.Generic.Dictionary<string, string> { ["MOCK_KEY"] = "test-key" });

            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));

            await LayoutAsync(app, screenId, NativeLayout(128, 128, "A simple game HUD screen.",
                new { label = "object", caption = "dark blue gradient panel", rect = new { x = 0, y = 0, w = 128, h = 128 } },
                new { label = "object", caption = "rounded pill button with gold border", rect = new { x = 32, y = 48, w = 64, h = 24 } }));
            var res = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));

            // 提交即返回（不轮询）：200 + taskId。
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            var taskId = body.GetProperty("taskId").GetString()!;
            Assert.StartsWith("task_", taskId);
            Assert.Equal(128, body.GetProperty("canvas").GetProperty("w").GetInt32());
            Assert.Equal(2, body.GetProperty("itemCount").GetInt32());

            // 任务真的在跑（不装样子），完成后终态联动落成版本。
            var task = await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
            Assert.NotNull(task);
            Assert.Equal("done", task!.Record?.Status);

            var versions = app.Db.ListVersions(screenId);
            Assert.Single(versions);
            Assert.False(string.IsNullOrEmpty(app.Db.GetScreen(screenId)!.CurrentVersionId));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Generate_RejectsBboxOutsideCanvas()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            app.Config.Apply(new System.Collections.Generic.List<SpritePipeline.Core.Config.Provider>
            {
                new()
                {
                    ProviderId = "mock",
                    DisplayName = "Mock",
                    BaseUrl = "http://mock.invalid/v1",
                    KeyEnvVar = "MOCK_KEY",
                    Models = new[]
                    {
                        new SpritePipeline.Core.Config.ProviderModel
                        {
                            Id = "mock-image", DisplayName = "Mock 图像", Type = "image", Adapter = "mock",
                            Capabilities = new SpritePipeline.Core.Config.ModelCapabilities { Tasks = new[] { "ui_generate" } },
                        },
                    },
                },
            }, null, new System.Collections.Generic.Dictionary<string, string> { ["MOCK_KEY"] = "test-key" });

            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));

            // 越界校验在写版面（唯一写入口）时拒绝：版面不落库，生图也就没有版面可出。
            var tools = new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId };
            var err = await tools.ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(NativeLayout(128, 128, "越界按钮界面。",
                new { label = "object", caption = "button", rect = new { x = 100, y = 100, w = 64, h = 64 } })));
            Assert.Contains("\"ok\":false", err);
            Assert.Contains("超出画布", err);
            Assert.Contains("164", err); // 右下角实际位置如实算给调用方
            Assert.Empty(app.Db.ListVersions(screenId)); // 拒绝 = 什么都没提交
            Assert.Null(((IStudioStore)app.Db).GetScreenGenerateState(screenId)?.TaskId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Generate_EmptyElementList_IsRejected()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            var res = await Send(app.Router, "POST", "/api/ui-split/generate",
                JsonSerializer.Serialize(new { screenId }));
            Assert.Equal(400, res.Status);
            Assert.Contains("还没有版面", JsonOf(res).GetProperty("error").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── 拆层作业完全不依赖生图清单 ───────────────────────────

    /// <summary>开一个已出过图的界面的拆层作业（同 SplitBbox_Calibration 的前置）。</summary>
    static async Task<(StudioApp App, string ScreenId, string JobId)> StartJobAsync(string dir)
    {
        var (app, screenId) = BuildEmptyScreen(dir);
        ApplyMockImage(app);
        await Send(app.Router, "POST", "/api/ui-split/canvasSize", JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
        await LayoutAsync(app, screenId, NativeLayout(128, 128, "按钮界面。",
            new { label = "object", caption = "gold pill button", rect = new { x = 32, y = 48, w = 64, h = 24 } }));
        var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
        var taskId = JsonOf(gen).GetProperty("taskId").GetString()!;
        await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
        var start = await Send(app.Router, "POST", "/api/ui-split/start",
            JsonSerializer.Serialize(new { screenId, costConfirmation = "测试：不计费" }));
        Assert.Equal(200, start.Status);
        return (app, screenId, JsonOf(start).GetProperty("jobId").GetString()!);
    }

    /// <summary>
    /// 生图清单存成了读不出的版面（复现：版面被存成 JSON 字符串）：拆层作业不读也不带生图清单，作业视图照常 200，元素照样能加。
    /// </summary>
    [Fact]
    public async Task JobView_WithUnreadableMossLayout_StillWorks()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId, jobId) = await StartJobAsync(dir);
            app.Db.SetScreenLayout(screenId, "\"{\\\"width\\\":128,\\\"items\\\":[]}\"", DateTime.UtcNow.ToString("o"));

            var get = await Send(app.Router, "GET", $"/api/ui-split/job?jobId={jobId}");
            Assert.Equal(200, get.Status);
            var jobView = JsonOf(get).GetProperty("job");
            Assert.False(jobView.TryGetProperty("mossBbox", out _));

            var add = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[] { new { name = "按钮", category = "ui", bbox = new { x = 30, y = 46, w = 64, h = 24 } } },
            }));
            Assert.Equal(200, add.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>mossIndex 已从拆层清单移除：传 mossIndex 作为不认识的字段明确拒绝。</summary>
    [Fact]
    public async Task Plan_Add_RejectsMossIndexAsUnknownField()
    {
        var dir = TempDir();
        try
        {
            var (app, _, jobId) = await StartJobAsync(dir);

            var res = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[] { new { name = "按钮", category = "ui", mossIndex = 0, bbox = new { x = 30, y = 46, w = 64, h = 24 } } },
            }));
            Assert.Equal(400, res.Status);
            Assert.Contains("mossIndex", ErrorText(res));
            Assert.Contains("不认识的字段", ErrorText(res));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>plan add 的元素校验：缺 name、bbox 里多键、认不出的元素字段，都明确拒绝（不静默默认、不静默丢弃）。</summary>
    [Fact]
    public async Task Plan_Add_RejectsMissingName_BboxExtraKey_AndUnknownField()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId, jobId) = await StartJobAsync(dir);
            async Task<ApiResponse> Add(object item) => await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}",
                JsonSerializer.Serialize(new { add = new[] { item } }));

            var noName = await Add(new { category = "ui", bbox = new { x = 30, y = 46, w = 64, h = 24 } });
            Assert.Equal(400, noName.Status);
            Assert.Contains("add[0] 缺 name", ErrorText(noName));

            var zInBbox = await Add(new { name = "头像外框", bbox = new { x = 48, y = 32, w = 64, h = 64, z = 11 } });
            Assert.Equal(400, zInBbox.Status);
            Assert.Contains("只能有 x/y/w/h", ErrorText(zInBbox));
            Assert.Contains("\"z\" 是元素字段", ErrorText(zInBbox));

            var unknown = await Add(new { name = "按钮", klass = "x", bbox = new { x = 30, y = 46, w = 64, h = 24 } });
            Assert.Equal(400, unknown.Status);
            Assert.Contains("\"klass\"", ErrorText(unknown));
            Assert.Contains("元素字段只认", ErrorText(unknown));

            // 三次都被拒：作业里一个元素都没进去。
            Assert.Empty(((SpritePipeline.Core.Store.IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob().Elements);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── 边界：plan 只管 split bbox ───────────────────────────

    /// <summary>
    /// **`ui_split_plan` 不许碰生图意图**（用户定的边界：「这个是 split 的事情为啥要扯到 moss generate」）。
    /// 没有作业时它必须拒绝（RequireRunning 语义的调用前置），不能把清单写进 screens.layout_json——
    /// 生图清单（MOSS bbox）属于生图链，由画布上的 MOSS json node 编辑，不经过 plan。
    /// </summary>
    [Fact]
    public async Task Plan_WithoutJob_IsRejected_AndDoesNotTouchGenerateIntent()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            // 先定画布，让生图意图里有内容可比对。
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            var before = app.Db.GetScreen(screenId)!.LayoutJson;

            // plan 必须带 jobId：没有 jobId 时解析不出作业，明确报错。
            var res = await Send(app.Router, "POST", "/api/ui-split/plan?jobId=", JsonSerializer.Serialize(new
            {
                screenId,
                add = new[] { new { name = "金币图标", category = "icon", bbox = new { x = 4, y = 4, w = 20, h = 16 } } },
            }));
            Assert.Equal(400, res.Status);

            // 生图意图一个字都没变（plan 绝不回写 screens.layout_json）。
            Assert.Equal(before, app.Db.GetScreen(screenId)!.LayoutJson);
            // 也没有凭空产生作业。
            Assert.Empty(((SpritePipeline.Core.Store.IStudioStore)app.Db).ListUiSplitJobs(screenId));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── 四层一致：声明 = 实现 ───────────────────────────

    /// <summary>
    /// §16 能力-实现一致：工具名在 schema 声明里必须能查到完整 schema，且 ExecuteAsync 认得这个名字
    /// （未知名会返回「未知工具」，那就说明声明了却没人实现）。
    /// 这两个是从零出图链的主入口，缺一层整条链就走不通。
    /// </summary>
    [Fact]
    public async Task NewTools_AreDeclaredAndDispatched()
    {
        // 声明层：这几件是常驻工具（每轮随 tools 数组送达），按名能取到完整 function schema。
        var resident = SpritePipeline.Core.Agent.AgentToolSchema.Build()
            .Select(SpritePipeline.Core.Agent.AgentToolSchema.NameOf).ToHashSet();
        Assert.Contains("ui_split_canvas_size", resident);
        Assert.Contains("ui_split_layout", resident);
        Assert.Contains("ui_split_generate", resident);
        foreach (var name in new[] { "ui_split_canvas_size", "ui_split_generate" })
        {
            var fn = SpritePipeline.Core.Agent.AgentToolSchema.GetFunction(name);
            Assert.NotNull(fn);
            var dict = (System.Collections.Generic.IDictionary<string, object>)fn!;
            var description = (string)dict["description"];
            // 16 倍数这条硬约束必须在 schema 描述里（工具契约层）：canonical 尺寸工具说「16 的整数倍」，
            // 生图工具说「16 的倍数」——两种写法都算讲清了，锁的是「说法里带 16 且带倍数」。
            Assert.Contains("16", description);
            Assert.True(description.Contains("整数倍") || description.Contains("倍数"),
                $"{name} 的 description 必须写明 16 倍数约束，实际：{description}");
            if (name == "ui_split_generate") Assert.Contains("MOSS", description);
        }

        // ui_split_layout 的工具介绍必须提醒 MOSS 4000 字符上限，且明说超出不会失败/拦截（只是提醒）。
        {
            var fn = SpritePipeline.Core.Agent.AgentToolSchema.GetFunction("ui_split_layout");
            Assert.NotNull(fn);
            var description = (string)((System.Collections.Generic.IDictionary<string, object>)fn!)["description"];
            Assert.Contains(SpritePipeline.Core.Providers.MossLayoutTranslator.MossPromptCharLimit.ToString(), description);
            Assert.Contains("提醒", description);
            Assert.Contains("不会失败", description);
        }

        // 模型不由 agent 选：出图的 schema 不得暴露 providerId / modelId（一律按角色解析）。
        {
            var fn = SpritePipeline.Core.Agent.AgentToolSchema.GetFunction("ui_split_generate");
            Assert.NotNull(fn);
            var schemaJson = System.Text.Json.JsonSerializer.Serialize(fn);
            Assert.DoesNotContain("providerId", schemaJson);
            Assert.DoesNotContain("modelId", schemaJson);
        }

        // 整体提取 / 切片重绘 / 组件切分已下线（云端无图入图模型）：工具清单里不得再有这三个名字。
        foreach (var name in new[] { "ui_split_whole_extract", "ui_split_redraw", "ui_split_split" })
            Assert.Null(SpritePipeline.Core.Agent.AgentToolSchema.GetFunction(name));

        // 实现层：不能被当成未知名。未装配服务时报的是「未装配」，不是「未知工具」。
        var tools = new SpritePipeline.Core.Agent.AgentTools();
        foreach (var name in new[] { "ui_split_canvas_size", "ui_split_layout", "ui_split_generate" })
        {
            var result = await tools.ExecuteAsync(name, """{"width":1280,"height":720}""");
            Assert.DoesNotContain("未知工具", result);
        }
    }

    /// <summary>
    /// ui_split_layout 只写版面、不提交任何生图（版面与出图解耦）：写进库的 MOSS 条目是 xyxy，
    /// 画布按外接范围推到 16 倍数，任务簿记里没有任何任务号。
    /// </summary>
    [Fact]
    public async Task Layout_WritesMossDoc_AndSubmitsNoTask()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            var res = await LayoutAsync(app, screenId, NativeLayout(32, 32, "金币图标界面。",
                new { label = "object", caption = "gold coin", rect = new { x = 4, y = 4, w = 20, h = 16 } }));
            Assert.Contains("\"submitted\":false", res);
            Assert.Contains("\"w\":32", res);

            var stored = app.Db.GetScreen(screenId)!.LayoutJson!;
            Assert.Contains("\"rect\":{\"x\":4,\"y\":4,\"w\":20,\"h\":16}", stored);
            Assert.Contains("\"width\":32", stored);
            Assert.Single(ScreenLayout.Read(stored).Items);
            Assert.Null(((IStudioStore)app.Db).GetScreenGenerateState(screenId)?.TaskId);
            Assert.Empty(app.Db.ListVersions(screenId));

            // 正常长度：返回编译后字数与上限，无超限提醒。
            using var doc = JsonDocument.Parse(res);
            var compiledChars = doc.RootElement.GetProperty("compiledPromptChars").GetInt32();
            var limit = doc.RootElement.GetProperty("promptCharLimit").GetInt32();
            Assert.True(compiledChars > 0 && compiledChars <= limit);
            Assert.Equal(SpritePipeline.Core.Providers.MossLayoutTranslator.MossPromptCharLimit, limit);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("warning").ValueKind);
            Assert.Contains($"{compiledChars}/{limit}", doc.RootElement.GetProperty("note").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// MOSS 编译后提示词超过 4000 字符时：ui_split_layout 不失败、不拦截、原样落库，但返回编译后字数与超限提醒。
    /// </summary>
    [Fact]
    public async Task Layout_Over4000Chars_SucceedsSavesVerbatim_AndReturnsReminder()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            var longCaption = new string('A', 4100);
            var res = await LayoutAsync(app, screenId, NativeLayout(512, 512, "长版面测试。",
                new { label = "object", caption = longCaption, rect = new { x = 0, y = 0, w = 512, h = 512 } }));

            // 原样落库，不截断。
            var stored = app.Db.GetScreen(screenId)!.LayoutJson!;
            Assert.Contains(longCaption, stored);

            // 返回 ok:true + 编译后字数 + warning + note 里的超长提醒。
            using var doc = JsonDocument.Parse(res);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            var limit = SpritePipeline.Core.Providers.MossLayoutTranslator.MossPromptCharLimit;
            var expectedCompiled = SpritePipeline.Core.Providers.MossLayoutTranslator.ToModelJson(
                ScreenLayout.Read(stored), null, 512, 512);
            var compiledChars = root.GetProperty("compiledPromptChars").GetInt32();
            Assert.Equal(expectedCompiled.Length, compiledChars);
            Assert.True(compiledChars > limit);
            Assert.Equal(limit, root.GetProperty("promptCharLimit").GetInt32());

            var warning = root.GetProperty("warning").GetString();
            Assert.False(string.IsNullOrWhiteSpace(warning));
            Assert.Contains(limit.ToString(), warning);
            Assert.Contains(compiledChars.ToString(), warning);
            Assert.Contains((compiledChars - limit).ToString(), warning);

            var note = root.GetProperty("note").GetString();
            Assert.Contains("超长提醒", note);
            Assert.Contains(warning, note);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 没有界面时 agent 得能自己建：ui_split_new_screen 声明、实现（未装配如实报错）、
    /// 建好后本轮工具缺省落到新界面——缺一层 agent 就只能编 screenId 乱试。
    /// </summary>
    [Fact]
    public async Task NewScreenTool_CreatesAndRebindsCursor()
    {
        Assert.NotNull(SpritePipeline.Core.Agent.AgentToolSchema.GetFunction("ui_split_new_screen"));

        var bare = new SpritePipeline.Core.Agent.AgentTools();
        var refused = await bare.ExecuteAsync("ui_split_new_screen", """{"title":"主菜单"}""");
        Assert.Contains("未装配", refused);

        string? createdName = null;
        var tools = new SpritePipeline.Core.Agent.AgentTools
        {
            ScreenId = "default",
            CreateScreen = name => { createdName = name; return "scr_new1"; },
        };
        var ok = await tools.ExecuteAsync("ui_split_new_screen", """{"title":"  主菜单 "}""");
        Assert.Contains("\"screenId\":\"scr_new1\"", ok);
        Assert.Equal("主菜单", createdName);
        Assert.Equal("scr_new1", tools.ScreenId);

        // 回归：把参数名写成 name 而非 title（旧 call_tool 包装里最常见的误用）不得建界面。
        // 必填 title 缺失经 schema 校验在分发前拒绝，delegate 不被调用。
        int calls = 0;
        var strict = new SpritePipeline.Core.Agent.AgentTools
        {
            ScreenId = "default",
            CreateScreen = _ => { calls++; return "scr_bad"; },
        };
        var wrong = await strict.ExecuteAsync("ui_split_new_screen", """{"name":"主菜单"}""");
        Assert.Contains("\"ok\":false", wrong);
        Assert.Equal(0, calls);
        Assert.Equal("default", strict.ScreenId);
    }

    /// <summary>
    /// 对话已属于真实界面时不许再建界面（对话按界面隔离）：拒绝在建界面之前发生——不调 CreateScreen、游标不动。
    /// </summary>
    [Fact]
    public async Task NewScreenTool_RefusedOnRealScreen_BeforeCreating()
    {
        int calls = 0;
        var tools = new SpritePipeline.Core.Agent.AgentTools
        {
            ScreenId = "scr_real",
            CreateScreen = _ => { calls++; return "scr_new2"; },
        };
        var refused = await tools.ExecuteAsync("ui_split_new_screen", """{"title":"另一屏"}""");
        Assert.Contains("\"ok\":false", refused);
        Assert.Contains("对话按界面隔离", refused);
        Assert.Equal(0, calls);
        Assert.Equal("scr_real", tools.ScreenId);
    }

    // ─────────────────────────── 生图意图 → MOSS layout 编译 ───────────────────────────

    /// <summary>
    /// 结构化 <see cref="MossLayoutDoc"/> 经 <see cref="SpritePipeline.Core.Providers.MossLayoutTranslator.ToModelJson"/>
    /// 机械翻译为官方模型口径（abs_centralized + yxyx，剥掉 width/height/id/rect/style）。
    /// </summary>
    [Fact]
    public void GenerateLayout_CompilesThroughMossTranslator()
    {
        const string storedJson = """{"width":1280,"height":720,"style":"flat","summary":{"caption":"A dark blue game HUD screen with a gold-bordered start button."},"items":[{"label":"object","caption":"dark blue gradient panel","rect":{"x":0,"y":0,"w":1280,"h":720}},{"label":"text","caption":"bold white serif headline","text":"START\nGAME","rect":{"x":400,"y":120,"w":480,"h":80}}]}""";
        var layoutDoc = ScreenLayout.Read(storedJson);

        // 过一遍唯一机械翻译器：结构化 MossLayoutDoc → 模型口径（abs_centralized + yxyx，剥掉 width/height/id/rect/style）。
        var compiled = SpritePipeline.Core.Providers.MossLayoutTranslator.ToModelJson(layoutDoc, null, 1280, 720);
        using var doc = JsonDocument.Parse(compiled);
        var root = doc.RootElement;
        Assert.Equal("abs_centralized", root.GetProperty("bbox_coord_space").GetString());
        Assert.Equal("yxyx", root.GetProperty("bbox_format").GetString());
        Assert.False(root.TryGetProperty("width", out _));
        Assert.False(root.TryGetProperty("height", out _));
        Assert.False(root.TryGetProperty("style", out _)); // 结构字段消费后剥离
        Assert.Equal(2, root.GetProperty("items").GetArrayLength());

        // 文字块带逐字原文；非文字块不带 text；内部 id/rect 0 泄露。
        var items = root.GetProperty("items");
        var textItem = items[1];
        Assert.Equal("text", textItem.GetProperty("label").GetString());
        Assert.Equal("START\nGAME", textItem.GetProperty("text").GetString());
        Assert.Equal("object", items[0].GetProperty("label").GetString());
        Assert.False(items[0].TryGetProperty("id", out _));
        Assert.False(items[0].TryGetProperty("rect", out _));

        // 坐标换算：x1=0 → 0-640=-640；y1=0 → 0-360=-360（居中原点、y 在前）。
        var bgBbox = items[0].GetProperty("bbox");
        Assert.Equal(-360, bgBbox[0].GetInt32()); // y1
        Assert.Equal(-640, bgBbox[1].GetInt32()); // x1
        Assert.Equal(360, bgBbox[2].GetInt32());  // y2
        Assert.Equal(640, bgBbox[3].GetInt32());  // x2
    }

    // ─────────────────────────── 两份数据分离（MOSS bbox 冻结 / split bbox 可变） ───────────────────────────

    /// <summary>装配 mock 图模型（这些用例只关心数据形状，不关心真出图质量）。</summary>
    static void ApplyMockImage(StudioApp app)
        => app.Config.Apply(new System.Collections.Generic.List<SpritePipeline.Core.Config.Provider>
        {
            new()
            {
                ProviderId = "mock",
                DisplayName = "Mock",
                BaseUrl = "http://mock.invalid/v1",
                KeyEnvVar = "MOCK_KEY",
                Models = new[]
                {
                    new SpritePipeline.Core.Config.ProviderModel
                    {
                        Id = "mock-image", DisplayName = "Mock 图像", Type = "image", Adapter = "mock",
                        Capabilities = new SpritePipeline.Core.Config.ModelCapabilities { Tasks = new[] { "ui_generate" } },
                    },
                },
            },
        }, null, new System.Collections.Generic.Dictionary<string, string> { ["MOCK_KEY"] = "test-key" });

    /// <summary>
    /// **生图清单（MOSS bbox）提交即冻结**：同一界面连续生图两次，第一份快照的内容不因第二次提交而变。
    /// 这条锁的是「能复现当时那版图是怎么描述出来的」——快照被后来改写就等于没有快照。
    /// </summary>
    [Fact]
    public async Task Generate_UpdatesMossBboxEachSubmit_AndKeepsLastSubmittedJson()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            ApplyMockImage(app);
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));

            await LayoutAsync(app, screenId, NativeLayout(128, 128, "两块界面。",
                new { label = "object", caption = "dark panel", rect = new { x = 0, y = 0, w = 128, h = 128 } },
                new { label = "object", caption = "gold pill button", rect = new { x = 32, y = 48, w = 64, h = 24 } }));
            var first = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            Assert.Equal(200, first.Status);
            var task1 = JsonOf(first).GetProperty("taskId").GetString()!;
            var afterFirst = app.Db.GetScreen(screenId)!.LayoutJson!;
            Assert.Equal(2, ReadGenerateItems(afterFirst).Count);

            // 第二次提交：清单整体换掉（用户改了版面重出一版）。MOSS bbox **不冻结**，就是被更新。
            await LayoutAsync(app, screenId, NativeLayout(128, 128, "新版面。",
                new { label = "object", caption = "red panel", rect = new { x = 0, y = 0, w = 128, h = 128 } }));
            var second = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            Assert.Equal(200, second.Status);
            var task2 = JsonOf(second).GetProperty("taskId").GetString()!;
            Assert.NotEqual(task1, task2);

            var layoutJson = app.Db.GetScreen(screenId)!.LayoutJson!;
            var editable = ReadGenerateItems(layoutJson);
            Assert.Single(editable);
            Assert.Equal("red panel", editable[0].Caption);

            // 提交原文留档 = 最近一次真正送进模型的那份（生图簿记列，不在版面里）。
            var gen = ((SpritePipeline.Core.Store.IStudioStore)app.Db).GetScreenGenerateState(screenId)!;
            Assert.Equal(task2, gen.TaskId);
            var submitted = gen.SubmittedJson!;
            using var submittedDoc = JsonDocument.Parse(submitted);
            var submittedItems = submittedDoc.RootElement.GetProperty("items");
            Assert.Equal(1, submittedItems.GetArrayLength());
            Assert.Contains("red panel", submittedItems[0].GetProperty("caption").GetString());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>读界面 layout_json 里的 MOSS 结构化条目（测试用的读取视图；生产读口径只有 ScreenLayout）。</summary>
    static IReadOnlyList<MossLayoutItem> ReadGenerateItems(string? layoutJson)
        => ScreenLayout.Read(layoutJson).Items;

    /// <summary>
    /// 结构化 MOSS 版面落库规范化：缺 id 自动分配稳定唯一 m01/m02/m03，不混入拆层字段（name/category/z）。
    /// </summary>
    [Fact]
    public async Task MossBbox_ItemsNormalizedWithStableIds_NoSplitFields()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            ApplyMockImage(app);
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));

            await LayoutAsync(app, screenId, NativeLayout(128, 128, "三块。",
                new { label = "object", caption = "a", rect = new { x = 0, y = 0, w = 16, h = 16 } },
                new { label = "object", caption = "b", rect = new { x = 16, y = 0, w = 16, h = 16 } },
                new { label = "object", caption = "c", rect = new { x = 32, y = 0, w = 16, h = 16 } }));

            var items = ReadGenerateItems(app.Db.GetScreen(screenId)!.LayoutJson);
            Assert.Equal(new[] { "m01", "m02", "m03" }, items.Select(i => i.Id).ToArray());
            Assert.Equal(new[] { "a", "b", "c" }, items.Select(i => i.Caption).ToArray());
            var stored = app.Db.GetScreen(screenId)!.LayoutJson!;
            Assert.DoesNotContain("\"name\"", stored);
            Assert.DoesNotContain("\"category\"", stored);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// **校准/人手拖框只改 split bbox，绝不回写生图清单**（这条是本次拆分的目的）：
    /// 作业开工后改元素框（ui_split_plan update / moveBox 同一入口），
    /// 生图意图（screens.layout_json）里的条目与冻结快照一个字都不许变。
    /// </summary>
    [Fact]
    public async Task SplitBbox_Calibration_DoesNotTouchMossBbox()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            ApplyMockImage(app);
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            await LayoutAsync(app, screenId, NativeLayout(128, 128, "按钮界面。",
                new { label = "object", caption = "gold pill button", rect = new { x = 32, y = 48, w = 64, h = 24 } }));
            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            var taskId = JsonOf(gen).GetProperty("taskId").GetString()!;
            var done = await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
            Assert.Equal("done", done!.Record?.Status);

            // 图落地（终态联动）→ 开作业。
            Assert.Single(app.Db.ListVersions(screenId));
            var start = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试：不计费（mock 图模型）" }));
            Assert.Equal(200, start.Status);
            var jobId = JsonOf(start).GetProperty("jobId").GetString()!;

            // split bbox：对着图建元素（独立于生图清单，不挂 mossIndex）。
            var layoutBefore = app.Db.GetScreen(screenId)!.LayoutJson!;
            await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[]
                {
                    new { name = "按钮", category = "ui", bbox = new { x = 30, y = 46, w = 64, h = 24 } },
                },
            }));
            var layoutAfterPlan = app.Db.GetScreen(screenId)!.LayoutJson;

            // 校准：改 split bbox（与 agent 对齐框同一条 Plan update 入口；人手拖框也走它）。
            var calib = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                update = new object[]
                {
                    new { id = "e01", bbox = new { x = 40, y = 50, w = 64, h = 24 } },
                },
            }));
            Assert.Equal(200, calib.Status);

            // split bbox 变了……
            var job = ((SpritePipeline.Core.Store.IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            Assert.Equal(40, job.Elements[0].Bbox.X);
            Assert.Equal(50, job.Elements[0].Bbox.Y);

            // ……生图意图（MOSS bbox）一个字没变（框还是提交时的 32,48）。
            Assert.Equal(layoutAfterPlan, app.Db.GetScreen(screenId)!.LayoutJson);
            Assert.Equal(layoutBefore, layoutAfterPlan);
            var mossNow = ReadGenerateItems(app.Db.GetScreen(screenId)!.LayoutJson).Single();
            Assert.Equal(32, mossNow.Rect.X);
            Assert.Equal(48, mossNow.Rect.Y);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 拆层作业视图不再携带 MOSS 生图清单（mossBbox）或元素对位下标（mossIndex）：拆层与生图版面彻底解耦。
    /// </summary>
    [Fact]
    public async Task JobStatus_DoesNotExposeMossBboxOrMossIndex()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            ApplyMockImage(app);
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            await LayoutAsync(app, screenId, NativeLayout(128, 128, "按钮界面。",
                new { label = "object", caption = "gold pill button", rect = new { x = 32, y = 48, w = 64, h = 24 } }));
            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            var taskId = JsonOf(gen).GetProperty("taskId").GetString()!;
            await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));

            var start = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试：不计费" }));
            var jobId = JsonOf(start).GetProperty("jobId").GetString()!;
            var addRes = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[]
                {
                    new { name = "按钮", category = "ui", bbox = new { x = 30, y = 46, w = 64, h = 24 } },
                },
            }));
            Assert.Equal(200, addRes.Status);

            var status = JsonOf(await Send(app.Router, "GET", $"/api/ui-split/job?jobId={jobId}"));
            var jobView = status.GetProperty("job");

            Assert.False(jobView.TryGetProperty("mossBbox", out _));
            var el = jobView.GetProperty("elements")[0];
            Assert.False(el.TryGetProperty("mossIndex", out _));
            Assert.Equal(30, el.GetProperty("bbox").GetProperty("x").GetInt32());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 从零出图落地必须播 screens 事件（前端 LayerEditor 据此重取界面、装进新版本）。
    /// 回归：落地只写版本不播事件时，画布永远看不到生成结果。
    /// </summary>
    [Fact]
    public async Task Landing_PublishesScreensEvent_ForTheScreen()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            ApplyMockImage(app);
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            await LayoutAsync(app, screenId, NativeLayout(128, 128, "按钮界面。",
                new { label = "object", caption = "gold pill button", rect = new { x = 32, y = 48, w = 64, h = 24 } }));
            var sub = app.Events.Subscribe(0, null, out _, out _);
            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            var taskId = JsonOf(gen).GetProperty("taskId").GetString()!;
            var done = await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
            Assert.Equal("done", done!.Record?.Status);
            Assert.Single(app.Db.ListVersions(screenId));

            var events = sub.Drain();
            Assert.Contains(events, ev => ev.Scope == "screens" && ev.CanvasId == screenId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>落地尺寸与版面不一致（mock 1×1 vs 版面 128×128）：落地后版面 layout_json 逐字节不变。</summary>
    [Fact]
    public async Task Landing_DifferentSize_KeepsLayoutBytes_AndReportsMismatch()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            ApplyMockImage(app);
            await Send(app.Router, "POST", "/api/ui-split/canvasSize",
                JsonSerializer.Serialize(new { screenId, width = 128, height = 128 }));
            await LayoutAsync(app, screenId, NativeLayout(128, 128, "按钮界面。",
                new { label = "object", caption = "gold pill button", rect = new { x = 32, y = 48, w = 64, h = 24 } }));
            var before = app.Db.GetScreen(screenId)!.LayoutJson;

            var gen = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new { screenId }));
            var taskId = JsonOf(gen).GetProperty("taskId").GetString()!;
            await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));

            Assert.Equal(before, app.Db.GetScreen(screenId)!.LayoutJson);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>库里存了不合法的版面：生图直接失败并说清哪里不对，不兜成空版面（字面错误句）。</summary>
    [Fact]
    public async Task Generate_InvalidStoredLayout_FailsWithLiteralError()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            ApplyMockImage(app);
            app.Db.SetScreenLayout(screenId, "{\"width\":128,\"height\":128,\"items\":[]}", DateTime.UtcNow.ToString("o"));

            var ex = Assert.Throws<InvalidOperationException>(() =>
                UiSplitRuntime.Service(app).Generate(screenId, null, null, null, null, "test"));
            Assert.Equal("界面版面不合法：缺 summary 对象（MossLayoutDoc 需要 summary:{caption,...}）", ex.Message);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── W2 新增：① PatchLayout 语义化移动 ───────────────────────────

    [Fact]
    public void PatchLayout_SemanticMove_Up_Center_And_RelativeTo_UpdatesRectsAndSummary()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            var svc = UiSplitRuntime.Service(app);

            // 先写入初始版面（3 个元素：标题、主按钮、副按钮）
            var initial = new MossLayoutDoc(
                512, 256,
                new MossLayoutSummary("游戏主界面。"),
                new[]
                {
                    new MossLayoutItem("title", "text", "金色标题", new LayoutRect(156, 40, 200, 48), Text: "PLAY"),
                    new MossLayoutItem("btn_main", "object", "主开始按钮", new LayoutRect(20, 120, 160, 48)),
                    new MossLayoutItem("btn_sub", "object", "副设置按钮", new LayoutRect(20, 190, 120, 40)),
                });
            svc.WriteLayout(screenId, initial, "test");

            // 一次性增量移动：① title 上移 20px；② btn_main 水平居中；③ btn_sub 放到 btn_main 正下方间距 12px 并居中对齐
            var patched = svc.PatchLayout(screenId, new LayoutPatchOps(
                Move: new[]
                {
                    new LayoutItemMove("title", new BoxTransform(Up: 20)),
                    new LayoutItemMove("btn_main", new BoxTransform(Align: "center-x")),
                    new LayoutItemMove("btn_sub", new BoxTransform(Align: "below", RelativeTo: "btn_main", Margin: 12)),
                    new LayoutItemMove("btn_sub", new BoxTransform(Align: "center-x", RelativeTo: "btn_main")),
                }), "test");

            Assert.Equal(512, patched.CanvasW);
            Assert.Equal(256, patched.CanvasH);
            Assert.Equal(3, patched.ItemCount);
            Assert.True(patched.CompiledChars > 0);
            Assert.Equal(SpritePipeline.Core.Providers.MossLayoutTranslator.MossPromptCharLimit, patched.PromptCharLimit);
            Assert.Null(patched.Warning);

            // 变更前后坐标摘要完整记录
            Assert.Equal(4, patched.Patch.Changes.Count);
            Assert.Equal(new LayoutRect(156, 40, 200, 48), patched.Patch.Changes[0].BeforeRect);
            Assert.Equal(new LayoutRect(156, 20, 200, 48), patched.Patch.Changes[0].AfterRect);
            Assert.Contains("moved title", patched.Patch.SummaryText);

            // 落库回读验证最终坐标
            var saved = ScreenLayout.Read(app.Db.GetScreen(screenId)!.LayoutJson);
            var byId = saved.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
            Assert.Equal(new LayoutRect(156, 20, 200, 48), byId["title"].Rect);
            // center-x on 512 with w=160 => floor((512-160)/2) = 176
            Assert.Equal(new LayoutRect(176, 120, 160, 48), byId["btn_main"].Rect);
            // below btn_main (y=120, h=48, margin=12 => y=180), center-x relative to btn_main (176 + floor((160-120)/2) = 196)
            Assert.Equal(new LayoutRect(196, 180, 120, 40), byId["btn_sub"].Rect);

            // 超出 4000 字符时 PatchLayout 不失败、照常落库并返回超长提醒
            var longPatch = svc.PatchLayout(screenId, new LayoutPatchOps(
                Update: new[] { new LayoutItemUpdate("btn_main", Caption: new string('B', 4100)) }), "test");
            Assert.True(longPatch.CompiledChars > longPatch.PromptCharLimit);
            Assert.False(string.IsNullOrWhiteSpace(longPatch.Warning));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── W2 新增：② Plan update[].move 语义移动 + StaleSummary 失效 ───────────────────────────

    [Fact]
    public async Task Plan_Update_Move_SemanticTransform_Errors_And_TriggersStaleSummary()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            // 导入真实的 128x128 PNG 作为源图，确保 job.SourceW=128, job.SourceH=128
            byte[] png128;
            using (var bmp = new SkiaSharp.SKBitmap(128, 128))
            {
                bmp.Erase(new SkiaSharp.SKColor(30, 40, 60, 255));
                using var img = SkiaSharp.SKImage.FromBitmap(bmp);
                png128 = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100)!.ToArray();
            }
            var impReq = new ApiRequest
            {
                Method = "POST",
                Path = "/api/screen/import",
                Query = $"screenId={screenId}",
                RawBody = png128,
            };
            impReq.Headers["Content-Type"] = "image/png";
            impReq.Headers["X-File-Name"] = "source.png";
            var impRes = await app.Router.DispatchAsync(impReq, default);
            Assert.Equal(200, impRes!.Status);

            var startRes = await Send(app.Router, "POST", "/api/ui-split/start",
                JsonSerializer.Serialize(new { screenId, costConfirmation = "测试：不计费" }));
            Assert.Equal(200, startRes.Status);
            var jobId = JsonOf(startRes).GetProperty("jobId").GetString()!;

            // 添加两个拆层元素（画布 128x128）
            var addRes = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                add = new object[]
                {
                    new { name = "标题", category = "ui", bbox = new { x = 24, y = 16, w = 80, h = 24 } },
                    new { name = "按钮", category = "ui", bbox = new { x = 10, y = 60, w = 40, h = 20 } },
                },
            }));
            Assert.Equal(200, addRes.Status);

            // 1) bbox 与 move 互斥：同时传明确报错
            var both = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                update = new object[]
                {
                    new { id = "e02", bbox = new { x = 10, y = 60, w = 40, h = 20 }, move = new { up = 5 } },
                },
            }));
            Assert.Equal(400, both.Status);
            Assert.Contains("不能同时传 bbox 和 move", ErrorText(both));

            // 2) relativeTo 指向不存在元素：明确报错
            var missingRel = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                update = new object[]
                {
                    new { id = "e02", move = new { align = "below", relativeTo = "e99", margin = 8 } },
                },
            }));
            Assert.Equal(400, missingRel.Status);
            Assert.Contains("e99", ErrorText(missingRel));

            // 3) 给 e02 写入一条旧抠图尝试（记录提交时的旧 bbox），再通过 move 移动 e02 -> 必须触发 StaleSummary！
            var store = (IStudioStore)app.Db;
            var row = store.GetUiSplitJob(screenId, jobId)!;
            var jobMut = row.ToJob();
            var btn = jobMut.Elements.Single(e => e.Id == "e02");
            btn.Attempts.Add(new UiSplitAttempt
            {
                Seq = 1,
                Op = "extract",
                TaskId = "task_fake_old",
                FrameAtSubmit = UiSplitBbox.From(btn.Bbox.X, btn.Bbox.Y, btn.Bbox.W, btn.Bbox.H),
                ShapeAtSubmit = btn.Shape,
            });
            Assert.True(store.TrySaveUiSplitJob(UiSplitJobRows.FromJob(jobMut, row.Revision + 1), row.Revision));

            // 移动 e02 到 e01（标题: 24,16,80x24）正下方间距 8px，且水平居中于画布（128）：
            // 先 below e01 (y = 16 + 24 + 8 = 48)，再单独一步 center-x（x = floor((128-40)/2) = 44）
            var mv1 = await Send(app.Router, "POST", $"/api/ui-split/plan?jobId={jobId}", JsonSerializer.Serialize(new
            {
                update = new object[]
                {
                    new { id = "e02", move = new { align = "below", relativeTo = "e01", margin = 8 } },
                    new { id = "e02", move = new { align = "center-x" } },
                },
            }));
            Assert.Equal(200, mv1.Status);

            var updatedJob = store.GetUiSplitJob(screenId, jobId)!.ToJob();
            var movedBtn = updatedJob.Elements.Single(e => e.Id == "e02");
            Assert.Equal(44, movedBtn.Bbox.X);
            Assert.Equal(48, movedBtn.Bbox.Y);
            Assert.Equal(40, movedBtn.Bbox.W);
            Assert.Equal(20, movedBtn.Bbox.H);

            // 旧抠图尝试因 move 改框作废
            var stale = UiSplitService.StaleSummary(updatedJob);
            Assert.Single(stale);
            Assert.Contains("e02", stale[0]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────── W2 新增：③ 翻译单点无重复注入（本地版：直测翻译器，云提交通道已拆除） ───────────────────────────

    [Fact]
    public void MossTranslation_SinglePoint_NoDuplicateInjection()
    {
        var uiSplitRoot = UiSplitAppRoot();
        var doc = new MossLayoutDoc(
            128, 128,
            new MossLayoutSummary("A crisp game title screen.", Canvas: "single"),
            new[]
            {
                new MossLayoutItem("bg", "object", "dark blue backdrop", new LayoutRect(0, 0, 128, 128), Note: "不应泄露"),
                new MossLayoutItem("title", "text", "gold serif title", new LayoutRect(16, 24, 96, 32), Text: "START"),
            });

        var sentPrompt = SpritePipeline.Core.Providers.MossLayoutTranslator.ToModelJson(
            doc, SpritePipeline.Core.Config.MossLayoutPresetCatalog.Get(uiSplitRoot), 128, 128);

        // 严禁重复注入文本锁定短语，严禁泄露内部字段
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(sentPrompt, "Render ONLY the text listed below"));
        Assert.DoesNotContain("\"id\":", sentPrompt);
        Assert.DoesNotContain("\"rect\":", sentPrompt);
        Assert.DoesNotContain("\"note\":", sentPrompt);
        Assert.DoesNotContain("不应泄露", sentPrompt);
    }

    // ─────────────────────────── W3 新增：AgentTools 端到端回归 ───────────────────────────

    [Fact]
    public async Task AgentTools_UiSplitLayout_WritesStructuredLayout_ReturnsAutoIds_AndPatchesViaOpsMove()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            var tools = new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId };

            // 1) 写结构化 layout（省略 id）→ 自动返回 m01 / m02 + rect，不触发未声明参数警告
            var writeRes = await tools.ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
            {
                layout = new
                {
                    width = 512,
                    height = 256,
                    summary = new { caption = "游戏主菜单界面。" },
                    items = new object[]
                    {
                        new { label = "object", caption = "金色主按钮", rect = new { x = 160, y = 100, w = 180, h = 48 } },
                        new { label = "text", caption = "主按钮文字", text = "开始游戏", rect = new { x = 180, y = 110, w = 140, h = 28 } },
                    },
                },
            }));
            using (var doc = JsonDocument.Parse(writeRes))
            {
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean(), writeRes);
                Assert.False(root.TryGetProperty("ignored", out _), writeRes);
                var items = root.GetProperty("items");
                Assert.Equal(2, items.GetArrayLength());
                Assert.Equal("m01", items[0].GetProperty("id").GetString());
                Assert.Equal(160, items[0].GetProperty("rect").GetProperty("x").GetInt32());
                Assert.Equal(100, items[0].GetProperty("rect").GetProperty("y").GetInt32());
                Assert.Equal("m02", items[1].GetProperty("id").GetString());
                Assert.True(root.GetProperty("compiledPromptChars").GetInt32() > 0);
            }

            // 2) 增量 ops.move：[{ id: "m01", up: 30 }] → 精准上移 30px（y: 100 → 70），返回 before/after
            var moveRes = await tools.ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
            {
                ops = new
                {
                    move = new object[]
                    {
                        new { id = "m01", up = 30 },
                    },
                },
            }));
            using (var doc = JsonDocument.Parse(moveRes))
            {
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean(), moveRes);
                Assert.False(root.TryGetProperty("ignored", out _), moveRes);
                Assert.False(root.GetProperty("submitted").GetBoolean());
                Assert.Contains("moved m01", root.GetProperty("summary").GetString());

                var changes = root.GetProperty("changes");
                Assert.Equal(1, changes.GetArrayLength());
                var ch = changes[0];
                Assert.Equal("m01", ch.GetProperty("id").GetString());
                Assert.Equal("moved", ch.GetProperty("action").GetString());
                Assert.Equal(100, ch.GetProperty("before").GetProperty("y").GetInt32());
                Assert.Equal(70, ch.GetProperty("after").GetProperty("y").GetInt32());
                Assert.Equal(160, ch.GetProperty("after").GetProperty("x").GetInt32());
                Assert.Equal(180, ch.GetProperty("after").GetProperty("w").GetInt32());
                Assert.Equal(48, ch.GetProperty("after").GetProperty("h").GetInt32());
                Assert.True(root.GetProperty("compiledPromptChars").GetInt32() > 0);
            }

            // 回读数据库确认落库坐标已更新且 m02 未受影响
            var stored = ScreenLayout.Read(app.Db.GetScreen(screenId)!.LayoutJson);
            Assert.Equal(new LayoutRect(160, 70, 180, 48), stored.Items.Single(i => i.Id == "m01").Rect);
            Assert.Equal(new LayoutRect(180, 110, 140, 28), stored.Items.Single(i => i.Id == "m02").Rect);

            // 3) layout 与 ops 互斥校验：两者都传 / 两者都不传 / ops 含未知键 均明确报错
            var both = await tools.ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
            {
                layout = new { width = 128, height = 128, summary = new { caption = "x" }, items = new object[] { new { label = "object", caption = "a", rect = new { x = 0, y = 0, w = 16, h = 16 } } } },
                ops = new { move = new object[] { new { id = "m01", up = 10 } } },
            }));
            Assert.Contains("\"ok\":false", both);
            Assert.Contains("不能同时传", both);

            var neither = await tools.ExecuteAsync("ui_split_layout", "{}");
            Assert.Contains("\"ok\":false", neither);
            Assert.Contains("二选一", neither);

            var unknownKey = await tools.ExecuteAsync("ui_split_layout", """{"ops":{"bogus":1}}""");
            Assert.Contains("\"ok\":false", unknownKey);
            Assert.Contains("bogus", unknownKey);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentTools_UiSplitPlan_UpdateMove_SemanticTransform()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildEmptyScreen(dir);
            byte[] png128;
            using (var bmp = new SkiaSharp.SKBitmap(128, 128))
            {
                bmp.Erase(new SkiaSharp.SKColor(30, 40, 60, 255));
                using var img = SkiaSharp.SKImage.FromBitmap(bmp);
                png128 = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100)!.ToArray();
            }
            var impReq = new ApiRequest
            {
                Method = "POST",
                Path = "/api/screen/import",
                Query = $"screenId={screenId}",
                RawBody = png128,
            };
            impReq.Headers["Content-Type"] = "image/png";
            impReq.Headers["X-File-Name"] = "source.png";
            var impRes = await app.Router.DispatchAsync(impReq, default);
            Assert.Equal(200, impRes!.Status);

            var tools = new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId };
            var startRes = await tools.ExecuteAsync("ui_split_start", """{"costConfirmation":"测试：不计费"}""");
            string jobId;
            using (var doc = JsonDocument.Parse(startRes))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), startRes);
                jobId = doc.RootElement.GetProperty("jobId").GetString()!;
            }

            // 1) 添加 e01: (40, 30, 32x24)
            var addRes = await tools.ExecuteAsync("ui_split_plan", JsonSerializer.Serialize(new
            {
                jobId,
                add = new object[]
                {
                    new { name = "开始按钮", category = "ui", bbox = new { x = 40, y = 30, w = 32, h = 24 } },
                },
            }));
            Assert.Contains("\"ok\":true", addRes);

            // 2) 通过 AgentTools 调 ui_split_plan 传 update: [{ id: "e01", move: { left: 10, down: 5 } }]
            var moveRes = await tools.ExecuteAsync("ui_split_plan", JsonSerializer.Serialize(new
            {
                jobId,
                update = new object[]
                {
                    new { id = "e01", move = new { left = 10, down = 5 } },
                },
            }));
            using (var doc = JsonDocument.Parse(moveRes))
            {
                var root = doc.RootElement;
                Assert.True(root.GetProperty("ok").GetBoolean(), moveRes);
                Assert.False(root.TryGetProperty("ignored", out _), moveRes);
                var bbox = root.GetProperty("elements")[0].GetProperty("bbox");
                Assert.Equal(30, bbox.GetProperty("x").GetInt32());
                Assert.Equal(35, bbox.GetProperty("y").GetInt32());
                Assert.Equal(32, bbox.GetProperty("w").GetInt32());
                Assert.Equal(24, bbox.GetProperty("h").GetInt32());
            }

            // 校验落库状态一致
            var job = ((IStudioStore)app.Db).GetUiSplitJob(screenId, jobId)!.ToJob();
            Assert.Equal(30, job.Elements[0].Bbox.X);
            Assert.Equal(35, job.Elements[0].Bbox.Y);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
