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
/// 从零出图（ui_split_generate）的通道分派回归：提交必须按模型 adapter 分派——
/// - 任务式 adapter（`*_image_task`，如 SelfHost Qwen-Image）→ 任务式 runner（提交→轮询→取字节），
///   不得再落到一次性通道而报「无对应 Provider Adapter」；
/// - 一次性 adapter（`openai_image` 同形）→ 一次性 runner（同步 GenerateAsync）。
/// 两条路都必须走完终态落地：任务成功后生图意图里的 taskId 落成该 screen 的新版本。
///
/// 与 EditorRoutesTest 同一套装配（StudioApp + 测试内 stub Provider，不监听端口，串行集合内压短轮询间隔）。
/// </summary>
[Collection("ui-split-editor-serial")]
public class GenerateAdapterRoutingTest
{
    const string TaskAdapter = "mock_task_generate";
    const string OneShotAdapter = "mock_oneshot_generate";

    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-generate-routing-tests", Guid.NewGuid().ToString("N"));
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

    static byte[] OpaquePng(int w = 32, int h = 32)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(new SKColor(120, 160, 200, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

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

    /// <summary>任务式 stub：Submit 计数并返回假厂商 id，首次轮询即成功回一张图。</summary>
    sealed class StubTaskProvider : IImageTaskProvider, IKeylessProvider
    {
        public int SubmitCount;
        public string Adapter => TaskAdapter;

        public Task<string> SubmitAsync(ImageTaskRequest request, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
        {
            Interlocked.Increment(ref SubmitCount);
            return Task.FromResult("stub-" + Guid.NewGuid().ToString("N")[..8]);
        }

        public Task<ImageTaskPollResult> PollAsync(string providerTaskId, Provider provider, ProviderModel model,
            ProviderSecret secret, CancellationToken ct = default)
        {
            var png = OpaquePng();
            return Task.FromResult(ImageTaskPollResult.Ok((_, _) => Task.FromResult(png), "png"));
        }
    }

    /// <summary>一次性 stub：GenerateAsync 计数并同步返回一张图。</summary>
    sealed class StubOneShotProvider : IImageProvider, IKeylessProvider
    {
        public int GenerateCount;
        public string Adapter => OneShotAdapter;

        public Task<ImageGenerateResult> GenerateAsync(ImageGenerateRequest request, Provider provider,
            ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
        {
            Interlocked.Increment(ref GenerateCount);
            return Task.FromResult(new ImageGenerateResult { Images = new[] { OpaquePng() } });
        }
    }

    static (StudioApp App, string ScreenId, StubTaskProvider Task, StubOneShotProvider OneShot) BuildApp(string dir)
    {
        var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
        var app = new StudioApp(db, new Options { Root = dir });
        var taskStub = new StubTaskProvider();
        var oneShotStub = new StubOneShotProvider();
        app.Providers.Register(taskStub);
        app.Providers.Register(oneShotStub);
        app.Config.Apply(new List<Provider>
        {
            new()
            {
                ProviderId = "stub-task",
                DisplayName = "Stub 任务式",
                BaseUrl = "http://stub-task.invalid",
                KeyEnvVar = "",
                Models = new[]
                {
                    new ProviderModel
                    {
                        Id = "stub-task-model", DisplayName = "Stub 任务式模型", Type = "image",
                        Adapter = TaskAdapter, Capabilities = new ModelCapabilities(),
                    },
                },
            },
            new()
            {
                ProviderId = "stub-oneshot",
                DisplayName = "Stub 一次性",
                BaseUrl = "http://stub-oneshot.invalid",
                KeyEnvVar = "",
                Models = new[]
                {
                    new ProviderModel
                    {
                        Id = "stub-oneshot-model", DisplayName = "Stub 一次性模型", Type = "image",
                        Adapter = OneShotAdapter, Capabilities = new ModelCapabilities(),
                    },
                },
            },
        }, null, new Dictionary<string, string>(StringComparer.Ordinal));

        app.Db.CreateScreen("scr_generate_routing", "新建界面", DateTime.UtcNow.ToString("o"));
        return (app, "scr_generate_routing", taskStub, oneShotStub);
    }

    static async Task<string> SubmitGenerate(StudioApp app, string screenId, string providerId, string modelId)
    {
        // 版面只由 ui_split_layout 写（生图只读版面）：先把框写上画布，再提交。
        var tools = new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId };
        var layout = await tools.ExecuteAsync("ui_split_layout", JsonSerializer.Serialize(new
        {
            layout = new
            {
                width = 128,
                height = 128,
                summary = new { caption = "A simple game HUD screen.", canvas = "single" },
                items = new object[]
                {
                    new { label = "object", caption = "dark blue gradient panel", rect = new { x = 0, y = 0, w = 128, h = 128 } },
                },
            },
        }));
        Assert.Contains("\"ok\":true", layout);

        var res = await Send(app.Router, "POST", "/api/ui-split/generate", JsonSerializer.Serialize(new
        {
            screenId,
            providerId,
            modelId,
        }));
        Assert.Equal(200, res.Status);
        return JsonOf(res).GetProperty("taskId").GetString()!;
    }

    [Fact]
    public async Task TaskStyleAdapter_GoesThroughTaskRunner_AndLandsVersion()
    {
        var saved = ShortenPolling();
        var dir = TempDir();
        try
        {
            var (app, screenId, taskStub, oneShotStub) = BuildApp(dir);
            var taskId = await SubmitGenerate(app, screenId, "stub-task", "stub-task-model");

            var task = await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
            Assert.NotNull(task);
            // 修复前：这里会是 failed，错误「无对应 Provider Adapter for adapter=...」（一次性通道查表）。
            Assert.Equal("done", task!.Record?.Status);
            Assert.Null(task.Record?.Error);
            Assert.Equal(1, taskStub.SubmitCount);
            Assert.Equal(0, oneShotStub.GenerateCount);

            // 终态联动：生图意图里的 taskId 落成该 screen 的新版本（与一次性通道同一落地路径）。
            var screen = app.Db.GetScreen(screenId)!;
            Assert.False(string.IsNullOrEmpty(screen.CurrentVersionId));
        }
        finally
        {
            RestorePolling(saved);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task OneShotAdapter_GoesThroughOneShotRunner_AndLandsVersion()
    {
        var saved = ShortenPolling();
        var dir = TempDir();
        try
        {
            var (app, screenId, taskStub, oneShotStub) = BuildApp(dir);
            var taskId = await SubmitGenerate(app, screenId, "stub-oneshot", "stub-oneshot-model");

            var task = await app.Tasks.WaitForCompletionAsync(taskId, TimeSpan.FromSeconds(30));
            Assert.NotNull(task);
            Assert.Equal("done", task!.Record?.Status);
            Assert.Null(task.Record?.Error);
            Assert.Equal(1, oneShotStub.GenerateCount);
            Assert.Equal(0, taskStub.SubmitCount);

            var screen = app.Db.GetScreen(screenId)!;
            Assert.False(string.IsNullOrEmpty(screen.CurrentVersionId));
        }
        finally
        {
            RestorePolling(saved);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
