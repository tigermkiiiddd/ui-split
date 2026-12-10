using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using SpritePipeline.Core.Agent;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.UiSplit;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>串行集合：占用进程级测试注入点（StudioApp.ChatHandlerOverrideForTests）的用例不并行。</summary>
[CollectionDefinition("ui-split-agent-serial", DisableParallelization = true)]
public sealed class AgentSerialCollection
{
}

/// <summary>
/// 内置拆层 agent 链路的派发级回归：
/// 1) ReAct run：脚本化文本模型先调 ui_split_start / ui_split_plan，再给终稿——两轨落库、SSE、作业生效全链核对；
/// 2) /api/agent/* 路由契约形状（会话 CRUD、run 入参校验、压缩入口的如实降级）；
/// 3) POST /api/screen/generate（MockImage）提交 → 任务完成 → 变体落资产；
/// 4) Provider 设置路由读写回环（providers 全量保存 / user-prefs / provider-key，key 永不回显）；
/// 5) 会话两轨的游标增量读与成对截断。
/// StudioApp 不监听端口（本环境起不了监听）；config/providers.json 缺失走空配置 + 测试内直接装配 bundle。
/// 与 SessionKeyTest 同一串行集合：ChatHandlerOverrideForTests 是进程级测试注入点，不允许并行互踩。
/// </summary>
[Collection("ui-split-agent-serial")]
public class AgentRunTest
{
    internal static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static byte[] TinyPng(int w = 64, int h = 48)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(new SKColor(120, 160, 200, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    internal static async Task<ApiResponse> Send(
        ApiRouter router, string method, string path, string? body = null, Dictionary<string, string>? headers = null)
    {
        // 与 HttpServer 同口径拆 path/query：路由按 (method, 不含 query 的 path) 精确匹配。
        // 缺省带访客甲的会话头（数据接口要求已登录；需要验未登录的用例显式传 headers 覆盖）。
        var qAt = path.IndexOf('?');
        var req = new ApiRequest
        {
            Method = method,
            Path = qAt >= 0 ? path[..qAt] : path,
            Query = qAt >= 0 ? path[(qAt + 1)..] : "",
            Body = body ?? "",
        };
        if (headers != null)
            foreach (var kv in headers) req.Headers[kv.Key] = kv.Value;
        var res = await router.DispatchAsync(req, default);
        Assert.NotNull(res);
        return res!;
    }

    internal static JsonElement JsonOf(ApiResponse res)
    {
        using var doc = JsonDocument.Parse(res.BodyText);
        return doc.RootElement.Clone();
    }

    /// <summary>装配一个可跑 agent 的 StudioApp：临时库 + 空配置根 + 直接注入 provider bundle（mock 文本/图像模型）。
    /// env 缺省含 MOCK_KEY；传空字典可模拟「服务器侧没配 key」（会话键解析用例）。</summary>
    internal static (StudioApp App, string ScreenId) BuildApp(string dir, bool withImageModel = true,
        Dictionary<string, string>? env = null)
    {
        var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
        var app = new StudioApp(db, new Options { Root = dir });
        // 文本 adapter 注册（生产由 StudioApp 装配线接线；GET /api/providers 的 adapters.text 数据源）。
        app.Providers.Register(new MockTextProvider());

        // 直接装配 provider bundle（测试根没有 providers.json/.env；bundle 属性可写，装配口径同 Reload）。
        var models = new List<ProviderModel>
        {
            new() { Id = "qwen-mock", DisplayName = "Mock 文本", Type = "text", Adapter = "mock_text",
                    Capabilities = new ModelCapabilities { Vision = true } },
        };
        if (withImageModel)
            models.Add(new() { Id = "mock-image", DisplayName = "Mock 图像", Type = "image", Adapter = "mock",
                               Capabilities = new ModelCapabilities { Tasks = new[] { "ui_generate" } } });
        var provider = new Provider
        {
            ProviderId = "mock",
            DisplayName = "Mock",
            BaseUrl = "http://mock.invalid/v1",
            KeyEnvVar = "MOCK_KEY",
            Models = models.ToArray(),
        };
        app.Config.Apply(
            new List<Provider> { provider },
            new UserDefaults { Text = new TextModelDefault { ProviderId = "mock", ModelId = "qwen-mock" } },
            env ?? new Dictionary<string, string> { ["MOCK_KEY"] = "test-key" });

        // 界面 + 当前版本 + 代表图（拆 UI 开工要读变体字节）。
        var now = DateTime.UtcNow.ToString("o");
        app.Db.CreateScreen("scr_agent", "主界面", now);
        var png = TinyPng();
        var variantId = app.Assets.Save("scr_agent", "scr_agent", "imp_fixture", 0, png, "png");
        app.Db.SaveVersion(new StudioDb.VersionRow("scr_agent", "v1", variantId.ToString(), null, 64, 48, now));
        app.Db.SetCurrentVersion("scr_agent", "v1", now);
        return (app, "scr_agent");
    }

    /// <summary>脚本化文本模型：第 1/2 轮发 tool_call（start → plan，plan 的 jobId 从上一轮工具结果里取），第 3 轮给终稿。</summary>
    internal sealed class ScriptedHandler : HttpMessageHandler
    {
        readonly string _screenId;
        int _n;

        public ScriptedHandler(string screenId) => _screenId = screenId;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : request.Content.ReadAsStringAsync(ct).Result;
            _n++;
            object payload;
            if (_n == 1)
            {
                payload = ToolCallChunk("call_1", "ui_split_start",
                    JsonSerializer.Serialize(new { screenId = _screenId }));
            }
            else if (_n == 2)
            {
                // jobId 从上一轮工具结果回执里取（模拟真实模型读回执续调）。
                var jobId = ExtractLastJobId(body) ?? throw new InvalidOperationException("脚本：上一轮没有 jobId");
                payload = ToolCallChunk("call_2", "ui_split_plan", JsonSerializer.Serialize(new
                {
                    jobId,
                    add = new[]
                    {
                        new { name = "金币图标", category = "icon", bbox = new { x = 4, y = 4, w = 20, h = 16 }, z = 1 },
                    },
                }));
            }
            else
            {
                payload = new
                {
                    choices = new[] { new { delta = new { content = "版面已就绪：1 个元素，可以开始抠图。" }, finish_reason = "stop" } },
                };
            }
            var sse = "data: " + JsonSerializer.Serialize(payload) + "\n\n" + "data: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
        }

        internal static object ToolCallChunk(string id, string name, string args) => new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[] { new { index = 0, id, type = "function", function = new { name, arguments = args } } },
                    },
                    finish_reason = "tool_calls",
                },
            },
        };

        internal static string? ExtractLastJobId(string requestBody)
        {
            var at = requestBody.LastIndexOf("uis_", StringComparison.Ordinal);
            if (at < 0) return null;
            var end = at;
            // jobId 形如 uis_<8位hex>：字母数字与下划线连读（含 uis_ 里的下划线）。
            while (end < requestBody.Length && (char.IsAsciiLetterOrDigit(requestBody[end]) || requestBody[end] == '_')) end++;
            return requestBody[at..end];
        }
    }

    [Fact]
    public async Task AgentRun_Start_Plan_Final_WithSse()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir);
            // 脚本化文本模型经测试注入点接入路由（同一条 POST /api/agent/run 执行体全链跑通）。
            StudioApp.ChatHandlerOverrideForTests = _ => new ScriptedHandler(screenId);

            // SSE 观察者：run 起跑前订阅，收全程 scope=agent 事件。
            var sub = app.Events.Subscribe(0, null, out _, out _);
            var agentEvents = new List<(string? Kind, string? Screen, string? TaskId, string? CommandId)>();
            var drain = Task.Run(async () =>
            {
                while (true)
                {
                    var got = await sub.WaitAsync(TimeSpan.FromSeconds(2), default);
                    if (!got) continue;
                    foreach (var ev in sub.Drain())
                        if (ev.Scope == "agent")
                            agentEvents.Add((ev.AgentKind, ev.CanvasId, ev.TaskId, ev.CommandId));
                }
            });

            // 起 run：POST /api/agent/run（202 即返），进度经 SSE + GET 回源。
            var runRes = await Send(app.Router, "POST", $"/api/agent/run?projectId={screenId}",
                JsonSerializer.Serialize(new { message = "给主界面拆层" }));
            Assert.Equal(202, runRes.Status);
            var acc = JsonOf(runRes);
            Assert.True(acc.GetProperty("ok").GetBoolean());
            var runId = acc.GetProperty("runId").GetString()!;
            var sessionId = acc.GetProperty("sessionId").GetString()!;

            // 等终态：轮询回源快照（测试侧等待，非业务轮询——run 是本进程后台任务）。
            JsonElement snap = default;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var r = JsonOf(await Send(app.Router, "GET", $"/api/agent/run?projectId={screenId}&runId={runId}"));
                if (r.GetProperty("status").GetString() != "running") { snap = r; break; }
                await Task.Delay(50);
            }
            Assert.Equal("done", snap.GetProperty("status").GetString());
            Assert.Contains("版面已就绪", snap.GetProperty("reply").GetString());
            // 老契约字段名 projectId：承载 screenId。
            Assert.Equal(screenId, snap.GetProperty("projectId").GetString());
            Assert.Equal(sessionId, snap.GetProperty("sessionId").GetString());
            // usageOnly 轻量出口同形状。
            var usage = JsonOf(await Send(app.Router, "GET", $"/api/agent/run?projectId={screenId}&runId={runId}&usageOnly=1"));
            Assert.Equal("done", usage.GetProperty("status").GetString());
            Assert.True(usage.TryGetProperty("usage", out _));

            // 等 final 事件到达（事件驱动，收的是本进程 EventHub）。
            var evDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < evDeadline && !agentEvents.Any(e => e.Kind == "final"))
                await Task.Delay(20);
            sub.Dispose();

            // 落库核对：展示轨有 user/step/assistant 卡（无游标 = 契约口径的全量读 reset=true）；
            // LLM 轨 append-only 全程（user+assistant/tool_call+tool+终稿 ≥6 条）。
            var page = JsonOf(await Send(app.Router, "GET", $"/api/agent/session?projectId={screenId}&id={sessionId}"));
            Assert.True(page.GetProperty("reset").GetBoolean());
            // 展示轨 = user 首条 + 每个工具调用一张 step 卡 + 终稿 assistant（思考/说明并入 thought 卡，本轮无）。
            Assert.Equal(4, page.GetProperty("total").GetInt32());
            var texts = page.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString() ?? "").ToList();
            Assert.Contains(texts, t => t.Contains("给主界面拆层"));
            Assert.Contains(texts, t => t.Contains("⚙ ui_split_start"));
            Assert.Contains(texts, t => t.Contains("⚙ ui_split_plan"));
            Assert.Contains(texts, t => t.Contains("版面已就绪"));
            var llmLog = app.Db.ListAgentLlm(sessionId);
            Assert.True(llmLog.Count >= 6, "LLM 轨全程追加: " + llmLog.Count);
            Assert.Contains(llmLog, m => m.Role == "assistant" && m.ToolCalls is { Count: > 0 } && m.ToolCalls[0].Name == "ui_split_plan");

            // 拆 UI 作业核对：start + plan 真实生效（1 个 running 作业、1 个元素）。
            var svc = UiSplitRuntime.Service(app);
            var jobs = svc.ListJobs(screenId);
            Assert.Single(jobs);
            var job = jobs[0].ToJob();
            Assert.Equal(UiSplitJob.StatusRunning, job.Status);
            Assert.Single(job.Elements);
            Assert.Equal("金币图标", job.Elements[0].Name);

            // SSE 核对：started → step → final 全到，screenId / runId / sessionId 各就各位。
            Assert.Contains(agentEvents, e => e.Kind == "started" && e.Screen == screenId && e.TaskId == runId);
            Assert.Contains(agentEvents, e => e.Kind == "step" && e.TaskId == runId && e.CommandId == sessionId);
            Assert.Contains(agentEvents, e => e.Kind == "final" && e.Screen == screenId);
        }
        finally
        {
            StudioApp.ChatHandlerOverrideForTests = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* 临时目录删除失败不碍事 */ }
        }
    }

    /// <summary>脚本化文本模型：按序发 tool_call，用完给一句终稿。</summary>
    sealed class SequenceHandler : HttpMessageHandler
    {
        readonly (string Name, object Args)[] _calls;
        int _n;
        public SequenceHandler(params (string Name, object Args)[] calls) => _calls = calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var i = _n++;
            object payload = i < _calls.Length
                ? new
                {
                    choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id = $"call_{i}", type = "function",
                        function = new { name = _calls[i].Name, arguments = JsonSerializer.Serialize(_calls[i].Args) } } } },
                        finish_reason = "tool_calls" } },
                }
                : new { choices = new[] { new { delta = new { content = "界面建好了。" }, finish_reason = "stop" } } };
            var sse = "data: " + JsonSerializer.Serialize(payload) + "\n\ndata: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
        }
    }

    /// <summary>
    /// 没有界面（会话挂占位 default）时 agent 能自己开工：ui_split_new_screen 建界面 → 会话与 run 改挂过去
    /// → 在旧界面口播 moved（前端据此切过去）→ 之后不带 screenId 的工具落到新界面。
    /// </summary>
    [Fact]
    public async Task AgentRun_NewScreen_MovesSessionFromPlaceholder()
    {
        var dir = TempDir();
        try
        {
            var (app, _) = BuildApp(dir);
            StudioApp.ChatHandlerOverrideForTests = _ => new SequenceHandler(
                ("ui_split_new_screen", new { title = "游戏主菜单" }),
                ("ui_split_canvas_size", new { width = 1280, height = 720 }));

            var sub = app.Events.Subscribe(0, null, out _, out _);
            var agentEvents = new List<(string? Kind, string? Screen, string? Payload)>();
            var drain = Task.Run(async () =>
            {
                while (true)
                {
                    if (!await sub.WaitAsync(TimeSpan.FromSeconds(2), default)) continue;
                    foreach (var ev in sub.Drain())
                        if (ev.Scope == "agent")
                            lock (agentEvents) agentEvents.Add((ev.AgentKind, ev.CanvasId, ev.Payload));
                }
            });

            var acc = JsonOf(await Send(app.Router, "POST", "/api/agent/run?projectId=default",
                JsonSerializer.Serialize(new { message = "做一个游戏主菜单" })));
            var runId = acc.GetProperty("runId").GetString()!;
            var sessionId = acc.GetProperty("sessionId").GetString()!;

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && app.Runs.Get(runId)?.Status == "running")
                await Task.Delay(50);
            Assert.Equal("done", app.Runs.Get(runId)?.Status);

            // 界面建在本账号名下，画布尺寸落在它上面（canvas_size 没传 screenId，走的是改挂后的游标）。
            var screen = app.Db.ListScreens().Single(s => s.Name == "游戏主菜单");
            var savedDoc = ScreenLayout.Read(app.Db.GetScreen(screen.ScreenId)!.LayoutJson);
            Assert.Equal((1280, 720), (savedDoc.Width, savedDoc.Height));
            // 会话改挂：新界面下列得到、占位下不再有；run 快照也跟过去。
            Assert.Equal(screen.ScreenId, app.Db.GetAgentSessionRow(sessionId)!.ScreenId);
            Assert.Empty(app.Db.ListAgentSessions("default"));
            Assert.Equal(screen.ScreenId, app.Runs.Get(runId)!.ScreenId);

            var evDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < evDeadline)
            {
                lock (agentEvents) if (agentEvents.Any(e => e.Kind == "final")) break;
                await Task.Delay(20);
            }
            sub.Dispose();
            lock (agentEvents)
            {
                Assert.Contains(agentEvents, e => e.Kind == "moved" && e.Screen == "default" && e.Payload!.Contains(screen.ScreenId));
                Assert.Contains(agentEvents, e => e.Kind == "final" && e.Screen == screen.ScreenId);
            }
        }
        finally
        {
            StudioApp.ChatHandlerOverrideForTests = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* 临时目录删除失败不碍事 */ }
        }
    }

    [Fact]
    public async Task AgentRoutes_RunSessionShapes()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir, withImageModel: false);
            var created = JsonOf(await Send(app.Router, "POST", $"/api/agent/sessions?projectId={screenId}", "{}"));
            Assert.Equal(screenId, created.GetProperty("projectId").GetString());
            var sid = created.GetProperty("sessionId").GetString()!;

            var list = JsonOf(await Send(app.Router, "GET", $"/api/agent/sessions?projectId={screenId}"));
            Assert.True(list.ValueKind == JsonValueKind.Array && list.GetArrayLength() == 1);
            Assert.Equal(sid, list[0].GetProperty("sessionId").GetString());
            Assert.Equal(0, list[0].GetProperty("messageCount").GetInt32());

            // 缺 message → 400；模型解析不了 → 400（不把空 provider 记进 run 表）。
            var noMsg = await Send(app.Router, "POST", $"/api/agent/run?projectId={screenId}", "{}");
            Assert.Equal(400, noMsg.Status);
            var noModel = JsonOf(await Send(app.Router, "POST", $"/api/agent/run?projectId={screenId}",
                JsonSerializer.Serialize(new { sessionId = sid, message = "hi", providerId = "mock", modelId = "missing" })));
            Assert.True(noModel.TryGetProperty("error", out _));

            // 压缩入口：ui-split 不做压缩，如实回 nothing_to_compact。
            var compact = JsonOf(await Send(app.Router, "POST", $"/api/agent/session/compact?projectId={screenId}&sessionId={sid}", "{}"));
            Assert.Equal("nothing_to_compact", compact.GetProperty("status").GetString());

            // 本地消息补写 + 全量读。
            var msg = JsonOf(await Send(app.Router, "POST", $"/api/agent/session/message?projectId={screenId}&sessionId={sid}",
                JsonSerializer.Serialize(new { role = "user", text = "本地补一条" })));
            Assert.True(msg.GetProperty("ok").GetBoolean());
            var full = JsonOf(await Send(app.Router, "GET", $"/api/agent/session?projectId={screenId}&id={sid}"));
            Assert.True(full.GetProperty("reset").GetBoolean());
            Assert.False(full.GetProperty("canCompact").GetBoolean());

            var del = JsonOf(await Send(app.Router, "DELETE", $"/api/agent/session?projectId={screenId}&id={sid}"));
            Assert.True(del.GetProperty("ok").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ScreenGenerate_MockImage_EndsDone()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir);
            var res = await Send(app.Router, "POST", "/api/screen/generate", JsonSerializer.Serialize(new
            {
                screenId,
                providerId = "mock",
                modelId = "mock-image",
                prompt = "一张测试图",
                aspect = "1:1",
                count = 1,
            }));
            Assert.Equal(200, res.Status);
            var body = JsonOf(res);
            var taskId = body.GetProperty("taskId").GetString()!;

            var task = await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
            Assert.NotNull(task);
            Assert.Equal("done", task!.Record?.Status);
            Assert.NotEmpty(task.Record?.ResultVariantIds ?? Array.Empty<VariantId>());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProviderSettings_AdminWrites_PersistAndReload_ReadChannelIntact()
    {
        var dir = TempDir();
        try
        {
            var (app, _) = BuildApp(dir, withImageModel: false);
            Directory.CreateDirectory(Path.Combine(dir, "config"));

            // 本地单用户版（2026-12-10）：provider 配置走原仓库形态的网页写入口——
            // PUT providers 整份覆盖 providers.json（原子写 + .bak），PUT provider-key 写 .env，均热生效。
            var providersBody = JsonSerializer.Serialize(new
            {
                providers = new[]
                {
                    new
                    {
                        providerId = "cfg",
                        displayName = "配置保存",
                        baseUrl = "http://cfg.invalid/v1",
                        slbBaseUrl = "",
                        proxy = "",
                        keyEnvVar = "CFG_KEY",
                        models = new[]
                        {
                            new { id = "m1", displayName = "文本", type = "text", adapter = "openai_chat",
                                  capabilities = new { vision = true } },
                        },
                    },
                },
            });
            var put = await Send(app.Router, "PUT", "/api/admin/providers", providersBody);
            Assert.Equal(200, put.Status);
            // providers.json 真的落盘（SaveProviders 原子写）。
            Assert.True(File.Exists(Path.Combine(dir, "config", "providers.json")));
            var persisted = File.ReadAllText(Path.Combine(dir, "config", "providers.json"));
            Assert.Contains("\"cfg\"", persisted);

            // PATCH 不提供：设置页只有全量保存一种写法（§18），本地版亦然（裸 router 直返 null；
            // 生产 HttpServer 对 null 兜底 404）。
            var patch = await app.Router.DispatchAsync(new ApiRequest
            { Method = "PATCH", Path = "/api/admin/providers", Body = providersBody }, default);
            Assert.Null(patch);

            // 写 .env 的 key → hasKey 变 true；key 值永不回显。
            var keyPut = await Send(app.Router, "PUT", "/api/admin/provider-key",
                JsonSerializer.Serialize(new { keyName = "CFG_KEY", keyValue = "sk-secret-value" }));
            Assert.Equal(200, keyPut.Status);
            Assert.True(File.Exists(Path.Combine(dir, ".env")));
            var view = JsonOf(await Send(app.Router, "GET", "/api/providers"));
            var cfg = view.GetProperty("providers").EnumerateArray()
                .Single(p => p.GetProperty("providerId").GetString() == "cfg");
            Assert.True(cfg.GetProperty("hasKey").GetBoolean());
            Assert.DoesNotContain("sk-secret-value", (await Send(app.Router, "GET", "/api/providers")).BodyText);

            // 热生效：重载后的 bundle 里能解析到新 provider 的文本模型（ResolveConfiguredText 走运行态）。
            var (provider, model, err) = app.Config.ResolveConfiguredText("cfg", "m1");
            Assert.Null(err);
            Assert.Equal("cfg", provider!.ProviderId);
            Assert.Equal("m1", model!.Id);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>对话改挂的唯一入口只认占位源：占位对话能挪到新界面；已在真实界面的对话挪不动（对话按界面隔离）。</summary>
    [Fact]
    public void Store_MoveAgentSession_OnlyFromPlaceholder()
    {
        var dir = TempDir();
        try
        {
            var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var placeholder = AgentSessionOps.Create(AgentTools.NoScreenId);
            db.CreateAgentSession(placeholder);
            var real = AgentSessionOps.Create("scr_real");
            db.CreateAgentSession(real);

            Assert.True(db.MoveAgentSession(placeholder.SessionId, "scr_new"));
            Assert.Equal("scr_new", db.GetAgentSessionRow(placeholder.SessionId)!.ScreenId);

            Assert.False(db.MoveAgentSession(real.SessionId, "scr_other"));
            Assert.Equal("scr_real", db.GetAgentSessionRow(real.SessionId)!.ScreenId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>断言用序列化：不转义中文，子串比对才看得见占位文本原貌。</summary>
    static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>看图回合：start → view（source，附图）→ 终稿。捕获每次发给模型的请求体，供断言「当轮请求含图」。</summary>
    sealed class ViewScriptedHandler : HttpMessageHandler
    {
        readonly string _screenId;
        public readonly List<string> Bodies = new();

        public ViewScriptedHandler(string screenId) => _screenId = screenId;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : request.Content.ReadAsStringAsync(ct).Result;
            Bodies.Add(body);
            object payload;
            if (Bodies.Count == 1)
                payload = ScriptedHandler.ToolCallChunk("call_1", "ui_split_start", JsonSerializer.Serialize(new { screenId = _screenId }));
            else if (Bodies.Count == 2)
            {
                var jobId = ScriptedHandler.ExtractLastJobId(body) ?? throw new InvalidOperationException("脚本：没有 jobId");
                payload = ScriptedHandler.ToolCallChunk("call_2", "ui_split_view", JsonSerializer.Serialize(new { jobId, mode = "source" }));
            }
            else
                payload = new { choices = new[] { new { delta = new { content = "看过了。" }, finish_reason = "stop" } } };
            var sse = "data: " + JsonSerializer.Serialize(payload) + "\n\n" + "data: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
        }
    }

    /// <summary>看图附图：模型当轮请求仍含真图；落库的 LLM 日志只剩占位文本（用户决定 2026-11-29）。</summary>
    [Fact]
    public async Task AgentRun_ViewImage_ModelSeesImage_LogKeepsPlaceholder()
    {
        var dir = TempDir();
        try
        {
            var (app, screenId) = BuildApp(dir);
            var handler = new ViewScriptedHandler(screenId);
            StudioApp.ChatHandlerOverrideForTests = _ => handler;

            var runRes = await Send(app.Router, "POST", $"/api/agent/run?projectId={screenId}",
                JsonSerializer.Serialize(new { message = "看一下原图" }));
            Assert.Equal(202, runRes.Status);
            var acc = JsonOf(runRes);
            var runId = acc.GetProperty("runId").GetString()!;
            var sessionId = acc.GetProperty("sessionId").GetString()!;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var r = JsonOf(await Send(app.Router, "GET", $"/api/agent/run?projectId={screenId}&runId={runId}"));
                if (r.GetProperty("status").GetString() != "running") break;
                await Task.Delay(50);
            }

            // 第三次请求 = 看图工具组闭合之后：必须带真图（data URI）。
            Assert.Equal(3, handler.Bodies.Count);
            Assert.Contains("image_url", handler.Bodies[2]);
            Assert.Contains("base64,", handler.Bodies[2]);

            // 落库日志：占位文本在，data URI 不在。
            var llm = app.Db.ListAgentLlm(sessionId);
            var persisted = JsonSerializer.Serialize(llm, RelaxedJson);
            Assert.Contains(AgentSessionOps.ImageOmittedText, persisted);
            Assert.DoesNotContain("base64,", persisted);
            Assert.DoesNotContain("image_url", persisted);
        }
        finally
        {
            StudioApp.ChatHandlerOverrideForTests = null;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>所有落库路径（运行/导入/恢复）都经 AppendAgentLlm：带图部件落库即剥离，无图条目原样。</summary>
    [Fact]
    public void Store_AppendAgentLlm_StripsImageParts()
    {
        var dir = TempDir();
        try
        {
            var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var row = AgentSessionOps.Create("scr_img");
            db.CreateAgentSession(row);
            var sid = row.SessionId;
            var parts = new List<object>
            {
                new Dictionary<string, object> { ["type"] = "text", ["text"] = "（上面 1 张图是刚才 ui_split_view 里看图工具返回的画面）" },
                new Dictionary<string, object> { ["type"] = "image_url", ["image_url"] = new Dictionary<string, object> { ["url"] = "data:image/png;base64,AAAA" } },
            };
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "user", Content = parts });
            db.AppendAgentLlm(sid, new AgentLlmMessage { Role = "user", Content = "纯文本" });

            var llm = db.ListAgentLlm(sid);
            var json = JsonSerializer.Serialize(llm, RelaxedJson);
            Assert.DoesNotContain("base64,", json);
            Assert.Contains("ui_split_view 里看图工具返回的画面", json);
            Assert.Contains(AgentSessionOps.ImageOmittedText, json);
            Assert.Contains("纯文本", json);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>启动迁移：库里已有的看图附图行（旧版本写入，绕过写入口）重开库时改写为占位文本，幂等。</summary>
    [Fact]
    public void Migration_HistoricalImageRows_RewrittenOnOpen()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "studio.db");
        try
        {
            string sid;
            using (var db = StudioDb.Open(path))
            {
                var row = AgentSessionOps.Create("scr_mig");
                db.CreateAgentSession(row);
                sid = row.SessionId;
            }
            // 旧数据：直接写原始 JSON（含 data URI），不经 AppendAgentLlm。
            const string oldJson = """{"role":"user","content":[{"type":"text","text":"（1 张图是 ui_split_view 返回的画面）"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AAAA"}}]}""";
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO agent_session_llm_log(session_id, seq, json) VALUES ($id, 1, $json)";
                cmd.Parameters.AddWithValue("$id", sid);
                cmd.Parameters.AddWithValue("$json", oldJson);
                cmd.ExecuteNonQuery();
            }

            using (var db = StudioDb.Open(path))
            {
                var json = JsonSerializer.Serialize(db.ListAgentLlm(sid), RelaxedJson);
                Assert.DoesNotContain("base64,", json);
                Assert.Contains(AgentSessionOps.ImageOmittedText, json);
            }
            // 再开一次：已清过，不再改动（幂等）。
            using (var db = StudioDb.Open(path))
                Assert.Single(db.ListAgentLlm(sid));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Store_SessionCursorRead_TruncatePairing()
    {
        var dir = TempDir();
        try
        {
            var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var store = (IStudioStore)db;
            var row = AgentSessionOps.Create("scr_x");
            store.CreateAgentSession(row);
            var sid = row.SessionId;

            var user = AgentSessionOps.Msg("user", "第一条");
            store.AppendAgentMessage(sid, user);
            store.AppendAgentLlm(sid, new AgentLlmMessage { Role = "user", Content = "第一条", DisplayId = user.Id });
            store.AppendAgentMessage(sid, AgentSessionOps.Msg("step", "⚙ t1"));
            store.AppendAgentLlm(sid, new AgentLlmMessage { Role = "assistant", Content = "", ToolCalls = new List<ToolCallDto> { new() { Id = "c1", Name = "t1", Arguments = "{}" } } });
            store.AppendAgentLlm(sid, new AgentLlmMessage { Role = "tool", Content = "{}", ToolCallId = "c1" });
            store.AppendAgentMessage(sid, AgentSessionOps.Msg("assistant", "终稿"));
            store.AppendAgentLlm(sid, new AgentLlmMessage { Role = "assistant", Content = "终稿" });

            var meta = store.GetAgentSessionRow(sid);
            Assert.NotNull(meta);
            Assert.Equal(3, meta!.MessageCount);
            Assert.Equal(4, meta.LlmCount);

            // 游标命中（since=1, lastId=第一条 id）→ 增量 reset=false，只回后两条。
            var inc = store.ListAgentMessages(sid, 1, user.Id);
            Assert.False(inc.Reset);
            Assert.Equal(3, inc.Total);
            Assert.Equal(2, inc.Messages.Count);
            // 游标失配 → 全量 reset=true。
            var full = store.ListAgentMessages(sid, 1, "wrong");
            Assert.True(full.Reset);
            Assert.Equal(3, full.Messages.Count);

            // 成对截断（rerun 口径）：保留 user 锚点——展示轨 1 条；LLM 轨裁到 user 孪生（1 条）。
            AgentSessionOps.TruncateAfter(store, sid, user.Id);
            var after = store.ListAgentMessages(sid, null, null);
            Assert.Single(after.Messages);
            Assert.Single(store.ListAgentLlm(sid));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
