using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.Tasks;
using UiSplitServer.Db;

namespace UiSplitServer;

/// <summary>
/// ui-split 后端的路由装配。单页面应用的 API 面：健康检查、SSE 事件流、前端日志、screens。
/// 业务路由（ui-split / layer-draft / tasks / providers / import）由各 Register* 分部注册（partial 文件）。
/// </summary>
public sealed partial class StudioApp
{
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    internal static readonly TimeSpan SseHeartbeatInterval = TimeSpan.FromSeconds(15);

    readonly StudioDb _db;
    readonly Options _options;
    readonly EventHub _events = new();
    readonly ProviderRegistry _providers = new();
    readonly ProviderConfigBundle _config = new();
    readonly AssetStore _assets;
    readonly TaskRegistry _tasks;
    readonly ProviderConfigWatcher? _configWatcher;

    public ApiRouter Router { get; } = new();

    public StudioApp(StudioDb db, Options options)
    {
        _db = db;
        _options = options;
        // 生成链装配（ui-split root：config/providers.json + .env 都在 root 下，
        // 热 reload 对齐老仓库 §12b 口径）。key 只进运行态内存；日志/响应永不带 key。
        _config.ConfigPath = ProviderConfigLoader.GetConfigPath(options.Root);
        _config.PrefsPath = Path.Combine(options.Root, "config", "user_prefs.json");
        _config.EnvPath = ProviderConfigLoader.GetEnvPath(options.Root);
        _providers.Register(new MockImageProvider());
        _providers.Register(new OpenAiImageProvider());
        var preprocessor = new SpritePipelineServer.Media.SkiaReferenceImagePreprocessor();
        _providers.Register(new RunningHubImageProvider(preprocessor));
        _providers.Register(new FalImageTaskProvider(preprocessor));
        // 自托管 GPU 推理服务（创空间 GPU 层 / 本地 GPU 容器）：remove_split 的远端承载。
        // 默认不抢角色——providers.json 里 remove_split 角色指向魔搭拆图条目（云端通道，生产口径）；
        // 切 GPU 层 = 把 tasks 里的 remove_split 角色挪到 selfhost 模型上（同一角色只允许一个模型声明，见 deploy/GPU_TIER.md）。
        _providers.Register(new SelfHostedImageTaskProvider());
        // 本地 ComfyUI（自建工作流 + SpriteSplit* 节点，免鉴权）：splitChannel=local 时承接 remove_split / editor_inpaint。
        _providers.Register(new ComfyUiImageTaskProvider(options.Root));
        // 文本 provider（内置 agent 的 ReAct 链用；defaults.text 经 user_prefs 解析，缺省显式报错不兜底）
        _providers.Register(new OpenAiChatProvider());
        _providers.Register(new MockTextProvider());
        var reload = ProviderConfigReloader.Reload(_config, _providers);
        if (!reload.Ok)
            PipeLog.Warn("Providers", $"配置装载异常: {reload.Error}（缺省/空配置继续跑）");
        foreach (var stripped in reload.StrippedKeyEnvVars)
            PipeLog.Warn("Providers", $"免鉴权纠偏剥离 keyEnvVar: {stripped}");
        PipeLog.Info("Providers",
            $"装配完成 providers={reload.ProviderCount} withKey={reload.ProvidersWithKey} adapters={_providers.ImageAdapters.Length + _providers.ImageTaskAdapters.Length}");
        _assets = new AssetStore(db, Path.Combine(options.DataRoot, "assets"), _events);
        _tasks = new TaskRegistry(_providers, _assets, db, _config, _events);
        _tasks.Restore();
        // 配置文件热生效（providers.json / user_prefs.json / .env 改完即用，§12b）。
        _configWatcher = new ProviderConfigWatcher(
            new[] { _config.ConfigPath, _config.PrefsPath, _config.EnvPath },
            () =>
            {
                var r = ProviderConfigReloader.Reload(_config, _providers);
                PipeLog.Info("Providers", $"热重载 ok={r.Ok} providers={r.ProviderCount} withKey={r.ProvidersWithKey}");
                Publish("providers");
            },
            error => PipeLog.Error("Providers", $"热重载失败（旧配置继续跑）: {error}"));
        RegisterCoreRoutes();
        RegisterScreenRoutes();
        RegisterEventRoutes();
        RegisterImportRoutes();
        RegisterUiSplitRoutes();
        RegisterDraftRoutes();
        RegisterProjectFileRoutes();
        RegisterAssetPackageRoutes();
        RegisterTaskRoutes();
        RegisterAgentRoutes();
        RegisterGenerateRoutes();
        RegisterEditorRoutes();
    }

    // 生成链与拆层链的共享访问器（partial 路由分部文件用）。
    internal StudioDb Db => _db;
    internal EventHub Events => _events;
    internal TaskRegistry Tasks => _tasks;
    internal AssetStore Assets => _assets;
    internal ProviderRegistry Providers => _providers;
    internal ProviderConfigBundle Config => _config;
    internal Options AppOptions => _options;

    // 分部路由注册（实现见 StudioRoutes.*.cs 分部文件；无实现时调用被编译器省略）。
    partial void RegisterScreenRoutes();
    partial void RegisterImportRoutes();
    partial void RegisterUiSplitRoutes();
    partial void RegisterDraftRoutes();
    partial void RegisterProjectFileRoutes();
    partial void RegisterAssetPackageRoutes();
    partial void RegisterTaskRoutes();
    partial void RegisterAgentRoutes();
    partial void RegisterGenerateRoutes();

    void RegisterCoreRoutes()
    {
        Router.MapGet("/api/health", (_, _) => Task.FromResult(new ApiResponse
        {
            Status = 200,
            BodyText = JsonSerializer.Serialize(new
            {
                ok = true,
                app = "ui-split-server",
                startedAt = DateTime.UtcNow.ToString("o"),
            }, JsonOpts),
        }));

        // 前端关键事件落同一日志文件（规约 §12 全链路可追）。日志永不含 key。
        Router.MapPost("/api/clientlog", (req, _) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                var source = doc.RootElement.TryGetProperty("source", out var s) ? s.GetString() : null;
                var evt = doc.RootElement.TryGetProperty("event", out var e) ? e.GetString() : null;
                var message = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
                PipeLog.Info("ClientLog", $"[{source}] {evt}: {Trunc(message)}");
            }
            catch (Exception ex)
            {
                PipeLog.Warn("ClientLog", $"坏日志体: {Trunc(req.Body)} ({ex.Message})");
            }
            return Task.FromResult(new ApiResponse { Status = 200, BodyText = "{}" });
        });
    }

    static string? Trunc(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return s.Length <= 300 ? s : s[..300] + "…";
    }

    // ---------- SSE（契约与老仓库同族：事件只带 id 不带 payload，前端失效回源） ----------

    /// <summary>唯一写入口播一条变更。scope: screens / tasks / uisplit / drafts / providers / reset。</summary>
    public void Publish(string scope, string? screenId = null, string? taskId = null)
        => _events.Publish(scope, null, screenId, taskId);

    void RegisterEventRoutes()
    {
        Router.MapGet("/api/events", (req, ct) =>
        {
            var sinceStr = HttpServer.QueryParam(req.Query, "since");
            long.TryParse(sinceStr, out var since);
            return Task.FromResult(new ApiResponse
            {
                Status = 200,
                ContentType = "text/event-stream; charset=utf-8",
                StreamBody = (stream, ctk) => ServeEventStream(stream, since, ctk),
            });
        });
    }

    async Task ServeEventStream(Stream stream, long since, CancellationToken ct)
    {
        var sub = _events.Subscribe(since, null, out var replay, out var needReset);
        PipeLog.Info("SSE", $"客户端连接 since={(since > 0 ? since.ToString() : "首连")} 在线订阅={_events.SubscriberCount}");
        try
        {
            if (needReset) await WriteSseEvent(stream, _events.MakeReset(), ct);
            foreach (var ev in replay) await WriteSseEvent(stream, ev, ct);
            if (needReset || replay.Count > 0) await stream.FlushAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                var got = await sub.WaitAsync(SseHeartbeatInterval, ct);
                if (!got)
                {
                    var ping = Encoding.UTF8.GetBytes(": ping\n\n");
                    await stream.WriteAsync(ping, 0, ping.Length, ct);
                    await stream.FlushAsync(ct);
                    continue;
                }
                if (sub.TakeResetPending()) await WriteSseEvent(stream, _events.MakeReset(), ct);
                foreach (var ev in sub.Drain()) await WriteSseEvent(stream, ev, ct);
                await stream.FlushAsync(ct);
            }
        }
        catch (IOException) { /* 客户端断开,正常收尾 */ }
        catch (OperationCanceledException) { /* 服务端关停 */ }
        finally
        {
            sub.Dispose();
            PipeLog.Info("SSE", $"客户端断开 在线订阅={_events.SubscriberCount}");
        }
    }

    // ---------- screens（界面库 CRUD）见 StudioRoutes.Screens.cs：全部按访客租户隔离 ----------

    static JsonElement ParseBody(string body)
    {
        try { return JsonDocument.Parse(body).RootElement.Clone(); }
        catch { return default; }
    }

    static ApiResponse Json(int status, object payload) => new()
    {
        Status = status,
        BodyText = JsonSerializer.Serialize(payload, JsonOpts),
    };

    static ApiResponse JsonError(int status, string message) => new()
    {
        Status = status,
        BodyText = JsonSerializer.Serialize(new { error = message }, JsonOpts),
    };

    /// <summary>写一条 SSE 事件:id 行 + data 行(data JSON 契约见 EventHub 注释;agentKind/payload 供 scope=agent 流式对话)。</summary>
    static async Task WriteSseEvent(Stream stream, EventHub.PipelineEvent ev, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(new
        {
            seq = ev.Seq,
            scope = ev.Scope,
            screenId = ev.CanvasId, // EventHub 是照搬件：CanvasId 字段位承载 screenId
            taskId = ev.TaskId,
            rev = ev.Rev,
            commandId = ev.CommandId,
            agentKind = ev.AgentKind,
            payload = ev.Payload,
        }, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes($"id: {ev.Seq}\ndata: {json}\n\n");
        await stream.WriteAsync(bytes, 0, bytes.Length, ct);
    }
}
