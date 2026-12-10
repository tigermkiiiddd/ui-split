using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Agent;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;

namespace UiSplitServer;

/// <summary>
/// 内置拆层 agent 的 HTTP 面（与老仓库 /api/agent/* 契约同形，前端零改动）：
/// - 会话两轨（展示卡 + LLM 保真日志）的 CRUD 与游标增量读；
/// - POST /api/agent/run 异步起跑（202 即返 runId），进度经 SSE scope=agent（started/step/token/usage/final/error），
///   前端按 runId 回源 GET /api/agent/run；
/// - rerun/edit 的成对截断、本地消息补写。
/// ui-split 身份：老契约的 projectId 参数位承载 screenId（会话按界面隔离）；其余字段名原样保留。
/// </summary>
public sealed partial class StudioApp
{
    /// <summary>进程内 Agent 运行表（权威进度；SSE 只推 id，前端回源）。</summary>
    internal AgentRunStore Runs { get; } = new();
    /// <summary>agent 闹钟（进程内；RegisterAgentRoutes 装配并订阅 TaskSettled）。</summary>
    internal AgentAlarm Alarms { get; private set; } = null!;
    readonly ConcurrentDictionary<string, CancellationTokenSource> _agentRunCts = new();
    AgentRunConfig? _agentRunConfig;

    /// <summary>Agent 编排配置（config/agent.json，单源；懒装配一次）。</summary>
    internal AgentRunConfig AgentCfg => _agentRunConfig ??= AgentRunConfig.LoadFromRoot(AppOptions.Root);

    AgentSkillCatalog? _agentSkills;

    /// <summary>
    /// Skill 目录（&lt;root&gt;/config/agent_skills，懒装配一次）。根解析与 providers.json 同一口径：
    /// 都从 AppOptions.Root 出发（Docker WORKDIR=/app 时 config/ 与二进制同级；开发时逐级找到 ui-split/）。
    /// 目录缺失 = 空目录，skill 工具明确报「未装配」，不静默假装有知识。
    /// </summary>
    internal AgentSkillCatalog AgentSkills => _agentSkills ??= AgentSkillCatalog.LoadFromRoot(AppOptions.Root);

    /// <summary>
    /// 测试注入点（同程序集回归用）：非 null 时 chat 客户端用它造 handler（脚本化文本模型），
    /// 生产恒为 null 走 HttpProxyHandlerFactory。参数 = 该 provider 的代理地址。
    /// </summary>
    internal static Func<string?, System.Net.Http.HttpMessageHandler>? ChatHandlerOverrideForTests;

    /// <summary>装配 AgentTools（拆层工具 + 会话界面游标 + 用户字体根 + skill 目录）。</summary>
    AgentTools BuildAgentTools(string screenId, string? runId)
    {
        var tools = new AgentTools(
            UiSplitRuntime.Service(this),
            fontRoot: AppOptions.Root,
            skills: AgentSkills);
        tools.ScreenId = screenId;
        tools.RunId = runId;
        return tools;
    }

    partial void RegisterAgentRoutes()
    {
        // Provider 设置路由（设置页读通道）在同一注册时序内挂上（StudioApp 没有它的 partial 声明位）。
        RegisterSettingsRoutes();

        // agent 闹钟：登记的异步任务终态 → 叫醒登记它的会话（同会话合并 3 秒；会话忙则顺延到 run 结束）。
        Alarms = new AgentAlarm(Runs.AnyRunningInSession, WakeAgentFromAlarm, TimeSpan.FromSeconds(3));
        Tasks.TaskSettled += rec => Alarms.OnTaskSettled(rec.TaskId, rec.Status, rec.Error);

        // GET/POST /api/admin/agent-config — 内容口径开关（config/agent.json 的 contentDirect，热生效）。
        // GET 回显当前值；POST { contentDirect: bool } 落盘并即时切换；落盘失败如实回 500（不静默吞）。
        Router.MapGet("/api/admin/agent-config", (req, ct) =>
            Task.FromResult(Json(200, new { contentDirect = AgentCfg.ContentDirect })));
        Router.MapPost("/api/admin/agent-config", (req, ct) =>
        {
            var body = ParseBody(req.Body);
            if (body.ValueKind != JsonValueKind.Object
                || !body.TryGetProperty("contentDirect", out var flag)
                || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Task.FromResult(Json(400, new { error = "contentDirect（布尔）必填" }));
            var next = flag.GetBoolean();
            if (!AgentCfg.SetContentDirect(next))
                return Task.FromResult(Json(500, new { error = "内容口径落盘失败（agent.json 读写异常），本次切换作废" }));
            return Task.FromResult(Json(200, new { contentDirect = AgentCfg.ContentDirect }));
        });

        // ───────── 以下路由全部要求已登录魔搭账号（租户 = 账号 sub）─────────
        // 未登录一律 401 指路：agent 的模型调用只认访客自己的额度，不用部署者的 .env key；
        // 会话列表/读写也只在本账号名下（别人的会话查不到）。

        // GET /api/agent/sessions?projectId=<screenId> — 列该界面的会话（新→旧；老契约字段名 projectId）。
        Router.MapGet("/api/agent/sessions", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            if (string.IsNullOrEmpty(screenId)) return Task.FromResult(Json(400, new { error = "projectId required" }));
            var list = Db.ListAgentSessions(screenId).Select(s => s.ToMeta()).ToList();
            return Task.FromResult(Json(200, list));
        });

        // GET /api/agent/sessions/export?projectId=<screenId> — 该界面全部会话的 sessions.json 原文（两轨全量，含 llm）。
        // 只给本地增量快照用：字节不解析，前端整份存 IndexedDB Blob；会话号走响应头 X-Session-Ids（同一次读库）。
        Router.MapGet("/api/agent/sessions/export", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            if (string.IsNullOrEmpty(screenId)) return Task.FromResult(Json(400, new { error = "projectId required" }));
            var (bytes, ids) = ProjectFiles().SessionsExport(screenId);
            return Task.FromResult(new ApiResponse
            {
                Status = 200,
                ContentType = "application/octet-stream",
                BodyBytes = bytes,
                Headers = new Dictionary<string, string> { ["X-Session-Ids"] = ids },
            });
        });

        // POST /api/agent/sessions?projectId=<screenId>  body { title?, canvasId? } — 新建会话（canvasId 是老字段，ui-split 忽略）。
        Router.MapPost("/api/agent/sessions", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            if (string.IsNullOrEmpty(screenId)) return Task.FromResult(Json(400, new { error = "projectId required" }));
            var body = ParseBody(req.Body);
            var title = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() : null;
            var s = AgentSessionOps.Create(screenId, title);
            Db.CreateAgentSession(s);
            PublishAgentSessionEvent(s.ScreenId, s.SessionId);
            return Task.FromResult(Json(200, SessionView(Db.ListAgentMessages(s.SessionId, null, null))));
        });

        // GET /api/agent/session?projectId=&id=[&since=&lastId=] — 只出口展示轨（Messages）；
        // LlmLog 是模型回放轨，前端不用，永不出口。游标对得上返回增量（reset=false），对不上返回全量（reset=true）。
        Router.MapGet("/api/agent/session", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            var sessionId = HttpServer.QueryParam(req.Query, "id") ?? HttpServer.QueryParam(req.Query, "sessionId");
            if (string.IsNullOrEmpty(screenId) || string.IsNullOrEmpty(sessionId))
                return Task.FromResult(Json(400, new { error = "projectId and id required" }));
            int? since = int.TryParse(HttpServer.QueryParam(req.Query, "since"), out var n) && n >= 0 ? n : null;
            try
            {
                var page = Db.ListAgentMessages(sessionId!, since, HttpServer.QueryParam(req.Query, "lastId"));
                if (!string.Equals(page.Meta.ScreenId, screenId, StringComparison.Ordinal))
                    return Task.FromResult(Json(404, new { error = "not found" }));
                return Task.FromResult(Json(200, SessionView(page)));
            }
            catch (InvalidOperationException)
            {
                return Task.FromResult(Json(404, new { error = "not found" }));
            }
        });

        // DELETE /api/agent/session?projectId=&id= — 删会话（两轨随删）。
        Router.MapDelete("/api/agent/session", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            var sessionId = HttpServer.QueryParam(req.Query, "id") ?? HttpServer.QueryParam(req.Query, "sessionId");
            if (string.IsNullOrEmpty(screenId) || string.IsNullOrEmpty(sessionId))
                return Task.FromResult(Json(400, new { error = "projectId and id required" }));
            var meta = Db.GetAgentSessionRow(sessionId!);
            if (meta == null || !string.Equals(meta.ScreenId, screenId, StringComparison.Ordinal))
                return Task.FromResult(Json(404, new { error = "not found" }));
            if (Runs.AnyRunning(screenId, sessionId!))
                return Task.FromResult(Json(409, new { error = "会话正在运行，先停止再删除", code = "session_busy" }));
            var ok = Db.DeleteAgentSession(sessionId!);
            if (ok) PublishAgentSessionEvent(screenId, sessionId);
            return Task.FromResult(Json(200, new { ok }));
        });

        // POST /api/agent/session/message?projectId=&sessionId=  body { role, text } — 本地补写的消息（不经 ReAct）。
        // user/assistant 同时进 LLM 日志（模型下轮可见）；step 是纯展示卡，不进日志。
        Router.MapPost("/api/agent/session/message", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            var sessionId = HttpServer.QueryParam(req.Query, "sessionId");
            if (string.IsNullOrEmpty(screenId) || string.IsNullOrEmpty(sessionId))
                return Task.FromResult(Json(400, new { error = "projectId and sessionId required" }));
            var body = ParseBody(req.Body);
            var text = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String
                ? tx.GetString() : null;
            if (string.IsNullOrWhiteSpace(text))
                return Task.FromResult(Json(400, new { error = "text required" }));
            var role = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("role", out var rl) && rl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(rl.GetString()) ? rl.GetString()!.Trim() : "assistant";
            if (role is not ("user" or "assistant" or "step"))
                return Task.FromResult(Json(400, new { error = "role must be user|assistant|step" }));
            var s = Db.GetAgentSessionRow(sessionId!);
            if (s == null || !string.Equals(s.ScreenId, screenId, StringComparison.Ordinal))
                return Task.FromResult(Json(404, new { error = "not found" }));
            var msg = AgentSessionOps.Msg(role, text!);
            AgentSessionOps.Append(Db, sessionId!, msg);
            if (role is "user" or "assistant")
                AgentSessionOps.AppendLlm(Db, sessionId!, new AgentLlmMessage
                {
                    Role = role,
                    Content = text!,
                    DisplayId = role == "user" ? msg.Id : null,
                });
            PublishAgentSessionEvent(screenId, sessionId);
            var after = Db.ListAgentMessages(sessionId!, null, null);
            return Task.FromResult(Json(200, new { ok = true, message = msg, session = SessionView(after) }));
        });

        // POST /api/agent/session/truncate?projectId=&sessionId=&messageId=&mode=after|from
        // 从指定消息处截断会话（rerun/edit）：两轨以 user 锚点成对裁剪。
        Router.MapPost("/api/agent/session/truncate", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            var sessionId = HttpServer.QueryParam(req.Query, "sessionId");
            var messageId = HttpServer.QueryParam(req.Query, "messageId");
            var mode = HttpServer.QueryParam(req.Query, "mode") ?? "after";
            if (string.IsNullOrEmpty(screenId) || string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(messageId))
                return Task.FromResult(Json(400, new { error = "projectId, sessionId and messageId required" }));
            var s = Db.GetAgentSessionRow(sessionId!);
            if (s == null || !string.Equals(s.ScreenId, screenId, StringComparison.Ordinal))
                return Task.FromResult(Json(404, new { error = "not found" }));
            if (Runs.AnyRunning(screenId, sessionId!))
                return Task.FromResult(Json(409, new { error = "会话正在运行，先停止再截断", code = "session_busy" }));
            if (mode is not ("after" or "from"))
                return Task.FromResult(Json(400, new { error = "mode must be after|from" }));
            try
            {
                if (mode == "from")
                    AgentSessionOps.TruncateFrom(Db, sessionId!, messageId!);
                else
                    AgentSessionOps.TruncateAfter(Db, sessionId!, messageId!);
                PublishAgentSessionEvent(screenId, sessionId);
                var after = Db.ListAgentMessages(sessionId!, null, null);
                return Task.FromResult(Json(200, new { ok = true, session = SessionView(after) }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Json(500, new { error = ex.Message }));
            }
        });

        // POST /api/agent/session/compact?projectId=&sessionId= — 压缩入口（前端契约保留）。
        // ui-split 不做压力压缩（会话短）：可见历史恒"没有可压缩的"，如实回 nothing_to_compact；
        // 运行中请求按会话互斥回 409（与 run 的追加日志互斥语义保持一致）。
        Router.MapPost("/api/agent/session/compact", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            var sessionId = HttpServer.QueryParam(req.Query, "sessionId") ?? HttpServer.QueryParam(req.Query, "id");
            if (string.IsNullOrEmpty(screenId) || string.IsNullOrEmpty(sessionId))
                return Task.FromResult(Json(400, new { error = "projectId and sessionId required" }));
            var s = Db.GetAgentSessionRow(sessionId!);
            if (s == null || !string.Equals(s.ScreenId, screenId, StringComparison.Ordinal))
                return Task.FromResult(Json(404, new { error = "not found" }));
            if (Runs.AnyRunning(screenId, sessionId!))
                return Task.FromResult(Json(409, new { error = "会话正在运行或压缩中", code = "session_busy" }));
            return Task.FromResult(Json(200, new { ok = true, status = "nothing_to_compact", canCompact = false }));
        });

        // POST /api/agent/run?projectId=<screenId> — 立即返回 runId；进度经 SSE scope=agent，前端 GET 回源。
        // **必须已登录魔搭账号**（租户 = sub）：模型调用只用访客自己的额度，绝不用部署者的 .env key。
        Router.MapPost("/api/agent/run", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            if (string.IsNullOrEmpty(screenId))
                return Task.FromResult(Json(400, new { error = "projectId required" }));
            var body = ParseBody(req.Body);
            string? message = null, sessionId = null, providerId = null, modelId = null, reasoningEffort = null;
            bool skipAppend = false;
            if (body.ValueKind == JsonValueKind.Object)
            {
                message = StrOfBody(body, "message");
                sessionId = StrOfBody(body, "sessionId");
                providerId = StrOfBody(body, "providerId");
                modelId = StrOfBody(body, "modelId");
                reasoningEffort = StrOfBody(body, "reasoningEffort");
                skipAppend = body.TryGetProperty("skipAppend", out var sa) && sa.ValueKind == JsonValueKind.True;
            }
            if (string.IsNullOrWhiteSpace(message))
                return Task.FromResult(Json(400, new { error = "message required" }));

            // 会话：显式 sessionId（须属于本界面且属于本账号），或自动新建
            AgentSessionRow session;
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                var existing = Db.GetAgentSessionRow(sessionId!);
                if (existing == null) return Task.FromResult(Json(404, new { error = "session not found" }));
                if (!string.Equals(existing.ScreenId, screenId, StringComparison.Ordinal))
                    return Task.FromResult(Json(403, new { error = "session belongs to another screen" }));
                session = existing;
            }
            else
            {
                session = AgentSessionOps.Create(screenId!);
                Db.CreateAgentSession(session);
            }
            var sid = session.SessionId;

            // 模型解析 / 会话互斥 / 起跑全部在 LaunchAgentRun（与闹钟唤醒共用一份实现）。
            var launch = LaunchAgentRun(screenId!, sid, message!,
                providerId, modelId, reasoningEffort, skipAppend, displayUserBubble: true);
            if (!launch.Ok) return Task.FromResult(Json(launch.Status, new { error = launch.Error, code = launch.Code }));
            return Task.FromResult(Json(202, new { ok = true, runId = launch.RunId, sessionId = sid, status = "running" }));
        });

        // GET /api/agent/run?projectId=&runId=[&usageOnly=1] — SSE 失效后回源快照。
        // usageOnly=1：只回 status + usage（前端每个 step 事件取一次最新实测 token，不拉整份快照）。
        Router.MapGet("/api/agent/run", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            var runId = HttpServer.QueryParam(req.Query, "runId");
            if (string.IsNullOrEmpty(screenId) || string.IsNullOrEmpty(runId))
                return Task.FromResult(Json(400, new { error = "projectId and runId required" }));
            var snap = Runs.Get(runId!);
            if (snap == null) return Task.FromResult(Json(404, new { error = "not found" }));
            if (!string.Equals(snap.ScreenId, screenId, StringComparison.Ordinal))
                return Task.FromResult(Json(403, new { error = "projectId mismatch" }));
            var usageOnly = HttpServer.QueryParam(req.Query, "usageOnly") is "1" or "true";
            if (usageOnly)
                return Task.FromResult(Json(200, new
                {
                    runId = snap.RunId,
                    status = snap.Status,
                    usage = snap.Usage == null ? null : new
                    {
                        promptTokens = snap.Usage.PromptTokens,
                        completionTokens = snap.Usage.CompletionTokens,
                        cachedTokens = snap.Usage.CachedTokens,
                        maxContextTokens = snap.UsageContextLimit,
                    },
                }));
            return Task.FromResult(Json(200, ToAgentDto(snap)));
        });

        // POST /api/agent/run/cancel?projectId=&runId= — 取消正在运行的 Agent。
        Router.MapPost("/api/agent/run/cancel", (req, ct) =>
        {
            var screenId = HttpServer.QueryParam(req.Query, "projectId");
            var runId = HttpServer.QueryParam(req.Query, "runId");
            if (string.IsNullOrEmpty(screenId) || string.IsNullOrEmpty(runId))
                return Task.FromResult(Json(400, new { error = "projectId and runId required" }));
            var snap = Runs.Get(runId!);
            if (snap == null) return Task.FromResult(Json(404, new { error = "not found" }));
            if (!string.Equals(snap.ScreenId, screenId, StringComparison.Ordinal))
                return Task.FromResult(Json(403, new { error = "projectId mismatch" }));
            if (_agentRunCts.TryGetValue(runId!, out var cts))
            {
                cts.Cancel();
                return Task.FromResult(Json(200, new { ok = true, status = "cancelling" }));
            }
            return Task.FromResult(Json(200, new { ok = false, status = snap.Status, error = "运行未在进行或已结束" }));
        });
    }

    /// <summary>
    /// 起一轮 agent run——POST /api/agent/run 与闹钟唤醒共用的唯一起跑入口（禁止各写一份）。
    /// 会话须已存在且已归属该界面。displayUserBubble=false 时 user 消息只进 LLM 轨（闹钟注记不冒充用户发言）。
    /// </summary>
    internal AgentRunLaunch LaunchAgentRun(string screenId, string sid,
        string message, string? providerId, string? modelId, string? reasoningEffort, bool skipAppend, bool displayUserBubble)
    {
        // 模型解析（唯一入口，含缺省）：显式 providerId/modelId 优先，缺省 = 服务器配置的默认文本模型
        // （内存覆盖层 > user_prefs.json 基线）；解析不了就当场失败——不允许「先跑起来再挑一个」的替身规则。
        var (chatProvider, chatModel, modelErr) = Config.ResolveConfiguredText(providerId, modelId);
        if (modelErr != null) return AgentRunLaunch.Fail(400, modelErr, null);

        // 会话互斥：同会话同时只允许一个 run（压缩等价物也不存在）。
        if (Runs.AnyRunning(screenId, sid))
            return AgentRunLaunch.Fail(409, "会话正在运行或压缩中", "session_busy");

        var snap = Runs.Create(screenId, sid);
        string? userDisplayId = null;
        var appendUserTurn = !skipAppend;
        if (appendUserTurn && displayUserBubble)
        {
            var userMsg = AgentSessionOps.Msg("user", message, null, snap.RunId);
            AgentSessionOps.Append(Db, sid, userMsg);
            userDisplayId = userMsg.Id;
        }
        PipeLog.Info("Api", $"POST /api/agent/run accepted runId={snap.RunId} sessionId={sid} screen={screenId} model={chatProvider!.ProviderId}/{chatModel!.Id}");
        PublishAgent(snap, "started");

        var runId = snap.RunId;
        var resolvedProviderId = chatProvider.ProviderId;
        var resolvedModelId = chatModel.Id;
        var cts = new CancellationTokenSource();
        _agentRunCts[runId] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteAgentRunAsync(runId, sid, screenId, message, resolvedProviderId, resolvedModelId,
                    reasoningEffort, userDisplayId, appendUserTurn, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // 步间/起步即被取消（LLM 流式中的取消已由 ReActRunner 转为 Cancelled 结果）。
                AgentSessionOps.Append(Db, sid, AgentSessionOps.Msg("assistant", "⚠ 本轮已被用户中断。", null, runId));
                // 取消信号以 user 角色系统注记进 LLM 轨（不伪装 assistant）——
                // 模型下轮知道上轮被用户打断（通常意味着方向不对/太慢），不是"答复已送达"。
                AgentSessionOps.AppendLlm(Db, sid, new AgentLlmMessage
                {
                    Role = "user",
                    Content = "[系统] 上一轮已被用户手动中断，未产生完整回复。请继续处理用户最新消息，完成未竟的任务。",
                    RunId = runId,
                });
                Runs.Fail(runId, "已中断");
                var failed = Runs.Get(runId);
                if (failed != null) PublishAgent(failed, "error");
            }
            catch (Exception ex)
            {
                PipeLog.Error("Api", $"Agent 后台失败 runId={runId}: {ex.Message}", ex);
                try
                {
                    AgentSessionOps.Append(Db, sid, AgentSessionOps.Msg("assistant", "错误: " + ex.Message, null, runId));
                    AgentSessionOps.AppendLlm(Db, sid, new AgentLlmMessage
                    {
                        Role = "user",
                        Content = $"[系统] 上一轮 Agent 运行异常中断（{ex.Message}），未产生答复。",
                        RunId = runId,
                    });
                }
                catch { /* ignore */ }
                Runs.Fail(runId, ex.Message);
                var failed = Runs.Get(runId);
                if (failed != null) PublishAgent(failed, "error");
            }
            finally
            {
                _agentRunCts.TryRemove(runId, out _);
                cts.Dispose();
                // 收尾后让攒着等本会话空闲的闹钟唤醒（run 结束的唯一出口，成功/失败/取消都经这里）。
                Alarms.OnRunEnded(sid);
            }
        }, cts.Token);

        return AgentRunLaunch.Accepted(runId);
    }

    /// <summary>
    /// 闹钟唤醒（AgentAlarm 的 wake 委托）：同会话起一轮 run，注记以 user 角色进 LLM 轨、展示卡只写一条「⏰」step。
    /// 返回 false = 此刻会话忙，由闹钟稍后重试。
    /// </summary>
    bool WakeAgentFromAlarm(string sessionId, IReadOnlyList<AgentAlarmSettle> batch)
    {
        var first = batch[0].Context;
        var row = Db.GetAgentSessionRow(sessionId);
        if (row == null)
        {
            PipeLog.Warn("Agent", $"闹钟唤醒跳过：会话已不存在 session={sessionId}");
            return true;
        }
        if (Runs.AnyRunningInSession(sessionId)) return false;

        var launch = LaunchAgentRun(row.ScreenId, sessionId,
            AgentAlarm.BuildNote(batch), first.ProviderId, first.ModelId, first.ReasoningEffort,
            skipAppend: false, displayUserBubble: false);
        if (!launch.Ok)
        {
            if (launch.Code == "session_busy") return false;
            // 起不来（如模型解析失败）：如实落展示卡，不静默吞。
            AgentSessionOps.Append(Db, sessionId,
                AgentSessionOps.Msg("step", "⏰ 任务结束，但 agent 无法被唤醒：" + launch.Error));
            PublishAgentSessionEvent(row.ScreenId, sessionId);
            PipeLog.Warn("Agent", $"闹钟唤醒失败 session={sessionId}: {launch.Error}");
            return true;
        }
        AgentSessionOps.Append(Db, sessionId,
            AgentSessionOps.Msg("step", "⏰ 任务结束：" + AgentAlarm.DescribeBatch(batch)));
        PublishAgentSessionEvent(row.ScreenId, sessionId);
        PipeLog.Info("Agent", $"闹钟唤醒 session={sessionId} runId={launch.RunId} 任务数={batch.Count}");
        return true;
    }

    /// <summary>
    /// 从一轮工具结果登记闹钟：只盯本 run 开始之后新建的任务（回显旧任务 id 的工具不算）；
    /// 登记前已经结束的（快速失败，终态订阅已错过）当场补一次终态。
    /// </summary>
    void ArmAgentAlarms(ReActStep step, AgentAlarmContext baseCtx, DateTime runStartedUtc)
    {
        foreach (var (taskId, tool) in AgentAlarm.ExtractTaskIds(step.Result, step.ToolName ?? ""))
        {
            var task = Tasks.Get(taskId);
            if (task?.Record is not { } rec || rec.CreatedAt < runStartedUtc) continue;
            Alarms.Arm(taskId, baseCtx with { ToolName = tool });
            var status = task.Status.ToString().ToLowerInvariant();
            if (status is "done" or "failed" or "cancelled") Alarms.OnTaskSettled(taskId, status, task.Error);
        }
    }

    /// <summary>一轮 Agent run 的执行体：组装工具/runner、落两轨日志、按步与终态播 SSE（老仓库同构，裁掉子代理与压缩）。</summary>
    async Task ExecuteAgentRunAsync(
        string runId,
        string sessionId,
        string screenId,
        string message,
        string providerId,
        string modelId,
        string? reasoningEffort,
        string? userDisplayId,
        bool appendUserTurn,
        CancellationToken ct)
    {
        var tools = BuildAgentTools(screenId, runId);
        var runStartedUtc = DateTime.UtcNow;
        // ui_split_task_status：任务只认已存在的界面（查无 = null，不区分「不存在」与「无权」——本地单用户无此区分）。
        tools.GetTaskStatus = taskId =>
        {
            var rec = Tasks.Get(taskId)?.Record;
            if (rec == null || Db.GetScreen(rec.ScreenId) == null) return null;
            return new { taskId = rec.TaskId, status = rec.Status, error = rec.Error, mediaKind = rec.MediaKind,
                createdAt = rec.CreatedAt, finishedAt = rec.FinishedAt };
        };
        // ui_split_new_screen：只许占位对话（NoScreenId）建界面（对话按界面隔离）。会话不存在就拒；
        // 建界面（与 POST /api/screens 同一入口）+ 本会话与本 run 改挂过去；
        // 在旧界面（占位）口播 moved（前端订阅的还是占位），前端据此切到新界面。
        tools.CreateScreen = name =>
        {
            var cur = Db.GetAgentSessionRow(sessionId);
            if (cur == null) throw new InvalidOperationException("对话不存在，不能新建界面");
            if (cur.ScreenId != AgentTools.NoScreenId) throw new InvalidOperationException(AgentTools.ScreenBoundRefusal(cur.ScreenId));
            var row = CreateScreenFor(name);
            var from = Runs.Get(runId)?.ScreenId ?? screenId;
            if (!Db.MoveAgentSession(sessionId, row.ScreenId))
                throw new InvalidOperationException("界面已建好，但对话改挂失败（会话不存在）：" + row.ScreenId);
            Runs.MoveScreen(runId, row.ScreenId);
            Events.Publish("agent", null, from, runId, commandId: sessionId, agentKind: "moved",
                payload: JsonSerializer.Serialize(new { screenId = row.ScreenId }, JsonOpts));
            PipeLog.Info("Agent", $"新建界面 {row.ScreenId} 会话 {sessionId} 由 {from} 改挂过去 run={runId}");
            return row.ScreenId;
        };

        // chat 客户端按 provider.Proxy 选代理（境外端点直连不可达，必须经本地代理）。
        // 测试注入点：ChatHandlerOverrideForTests 非 null 时走脚本 handler（同程序集回归用）。
        var chatProvider = Config.Providers.FirstOrDefault(p => p.ProviderId == providerId);
        var chat = ChatHandlerOverrideForTests != null
            ? new OpenAiToolChatClient(ChatHandlerOverrideForTests(chatProvider?.Proxy))
            : new OpenAiToolChatClient(HttpProxyHandlerFactory.CreateHandler(chatProvider?.Proxy));
        // 文本模型凭据 = bundle env（.env，运营者自己的 key；本地版无访客凭据层，EnvFactoryAsync 保持缺省 null）。
        var runner = new ReActRunner(chat, tools, Config, AgentCfg, AgentSkills);


        // 会话 LLM 日志（append-only）：原样回放作本轮请求前缀，本轮新消息经 AppendLlm 追加。
        var session0 = Db.GetAgentSessionRow(sessionId) ?? throw new InvalidOperationException("session not found: " + sessionId);
        var messagesPage = Db.ListAgentMessages(sessionId, null, null);
        var fullLlmLog = Db.ListAgentLlm(sessionId);
        var (llmHistory, llmSources) = AgentSessionOps.SeedWithSources(fullLlmLog);

        // SkipAppend（rerun/edit 重发）的前提：LLM 轨已有本轮 user 孪生。进程中断可能只落了展示轨
        //（run 起步即死，如后端重启杀 in-flight run）——缺孪生时强制补种，否则模型对着空种子/断头历史裸答。
        var appendUserTurnToLlm = appendUserTurn;
        if (!appendUserTurnToLlm && !AgentSessionOps.HasUserTwin(llmHistory, messagesPage.Messages, message))
        {
            appendUserTurnToLlm = true;
            userDisplayId ??= messagesPage.Messages.LastOrDefault(m =>
                m.Role == "user" && (m.Text ?? "").Trim() == message.Trim())?.Id;
            PipeLog.Warn("Agent", $"LLM 轨缺本轮 user 孪生（进程中断遗留），按补种处理 sessionId={sessionId}");
        }

        // 组装透明化：每轮落一条日志（回放条数/角色构成/是否追加 user），排查"agent 为什么没看到 X"的第一手证据。
        var roleStat = string.Join(" ", llmHistory.GroupBy(m => m.Role).OrderBy(g => g.Key).Select(g => $"{g.Key}×{g.Count()}"));
        PipeLog.Info("Agent", $"消息组装 session={sessionId} 回放={llmHistory.Count}条[{(llmHistory.Count > 0 ? roleStat : "空")}] 本轮追加user={(appendUserTurnToLlm ? "是" : "否")}");

        // 会话上一发成功请求的实测 prompt tokens（消息卡上盖章的 API usage）：跨 turn 继承，供上下文超限判定。
        long? lastRealPrompt = messagesPage.Messages
            .LastOrDefault(m => m.UsagePromptTokens is > 0)?.UsagePromptTokens;

        var result = await runner.RunAsync(new ReActRequest
        {
            ScreenId = screenId,
            Message = message,
            ProviderId = providerId,
            ModelId = modelId,
            ReasoningEffort = reasoningEffort,
            LlmHistory = llmHistory,
            LlmHistorySources = llmSources,
            LlmLogBaseCount = fullLlmLog.Count,
            LastRealPromptTokens = lastRealPrompt,
            AppendUserTurn = appendUserTurnToLlm,
            UserDisplayId = userDisplayId,
            RunId = runId,
            OnLlmAppend = m => AgentSessionOps.AppendLlm(Db, sessionId, m),
            OnUsage = (usage, contextLimit) =>
            {
                // 每次主 API 响应到达即更新 run 权威快照并播 usage 事件（前端按 runId 回源轻量出口）。
                if (Runs.UpdateUsage(runId, usage, contextLimit) && Runs.Get(runId) is { } usageSnap)
                    PublishAgent(usageSnap, "usage");
            },
        }, ct, onStep: step =>
        {
            Runs.AppendStep(runId, step);
            if (step.Kind == "tool")
                ArmAgentAlarms(step, new AgentAlarmContext(sessionId, providerId, modelId,
                    reasoningEffort, ToolName: ""), runStartedUtc);
            var s = Runs.Get(runId);
            if (s == null) return;
            if (step.Kind == "thought" && (!string.IsNullOrWhiteSpace(step.Content) || !string.IsNullOrWhiteSpace(step.Reasoning)))
            {
                // 说明文字 + 本轮思考同卡（思考在上、文字在下），步号盖章供前端流式卡按 runId+步号交棒
                var text = string.IsNullOrWhiteSpace(step.Content) ? "" : "💭 " + step.Content;
                var thoughtMsg = AgentSessionOps.Msg("thought", text, step.Reasoning, runId, step.Index);
                thoughtMsg.UsagePromptTokens = step.UsagePromptTokens;
                thoughtMsg.UsageCompletionTokens = step.UsageCompletionTokens;
                thoughtMsg.UsageCachedTokens = step.UsageCachedTokens;
                AgentSessionOps.Append(Db, sessionId, thoughtMsg);
            }
            if (step.Kind == "tool" && !string.IsNullOrEmpty(step.ToolName))
            {
                // 每个 tool_call 独立一条消息：调用参数 + 结果，一轮多 call 也不合并
                var line = "⚙ " + step.ToolName
                    + (string.IsNullOrEmpty(step.Arguments) ? "" : " " + TruncAgent(step.Arguments!, 120))
                    + (string.IsNullOrEmpty(step.Result) ? "" : "\n→ " + TruncAgent(step.Result!, 160));
                AgentSessionOps.Append(Db, sessionId, AgentSessionOps.Msg("step", line, null, runId));
            }
            if (step.Kind != "final")
                PublishAgent(s, "step");
        }, onToken: delta =>
        {
            Runs.AppendToken(runId, delta);
            var s = Runs.Get(runId);
            if (s == null) return;
            var payload = JsonSerializer.Serialize(new
            {
                step = delta.Step,
                contentDelta = delta.ContentDelta,
                reasoningDelta = delta.ReasoningDelta,
                resetStream = delta.ResetStream,
                notice = delta.Notice,
            }, JsonOpts);
            PublishAgent(s, "token", payload);
        });

        if (result.Ok)
        {
            // 终稿 assistant 卡同样盖章步号+usage，流式卡交棒/逐卡用量才对得上
            var finalStepIdx = result.Steps.LastOrDefault(s => s.Kind == "final")?.Index;
            // ask 终稿卡只是占位标记：问题在独立提问面板展示；固定话术只进 LLM 轨当回答锚点，不进聊天流。
            var finalText = result.Ask != null ? "" : (result.Reply ?? "（无回复）");
            var finalMsg = AgentSessionOps.Msg("assistant", finalText, result.ReasoningContent, runId, finalStepIdx);
            finalMsg.UsagePromptTokens = result.Usage?.PromptTokens;
            finalMsg.UsageCompletionTokens = result.Usage?.CompletionTokens;
            finalMsg.UsageCachedTokens = result.Usage?.CachedTokens;
            finalMsg.Ask = result.Ask;
            AgentSessionOps.Append(Db, sessionId, finalMsg);
            Runs.Complete(runId, result.Reply, result.ReasoningContent, result.Usage, result.Ask);
            var done = Runs.Get(runId);
            if (done != null) PublishAgent(done, "final");
        }
        else if (result.Cancelled)
        {
            // 用户中断：ReActRunner 已把真实的半截正文/思考补齐边界并落进 LLM 轨；
            // 宿主再追加 user 角色系统注记，明确中断来自用户，供下一条消息决定续接或改向。
            var hasPartial = !string.IsNullOrWhiteSpace(result.PartialContent);
            var card = hasPartial
                ? result.PartialContent + "\n\n⚠（以上为本轮被中断时已生成的半截内容，可能不完整）"
                : "⚠ 本轮回复被中断" + (string.IsNullOrWhiteSpace(result.Error) ? "。" : "：" + result.Error);
            AgentSessionOps.Append(Db, sessionId, AgentSessionOps.Msg("assistant", card, result.PartialReasoning, runId));
            AgentSessionOps.AppendLlm(Db, sessionId, new AgentLlmMessage
            {
                Role = "user",
                Content = "[系统] 上一轮回复被中断"
                    + (string.IsNullOrWhiteSpace(result.Error) ? "（用户手动中断）" : $"（{result.Error}）")
                    + "。上一条 assistant 已保留中断前生成的思考与正文，并补齐了思考边界；它不是完整答复。"
                    + "用户主动中断大概率表示对当时的思路或做法不满：先反思当前策略是否走偏（方向、口径、做法），"
                    + "需要就换策略，禁止把同一思路换个说法重推；再按用户下一条要求行动——"
                    + "明确要求继续才从已完成处接续，改变方向则以新要求为准。",
                RunId = runId,
            });
            Runs.Fail(runId, "已中断");
            var interrupted = Runs.Get(runId);
            if (interrupted != null) PublishAgent(interrupted, "error");
        }
        else
        {
            AgentSessionOps.Append(Db, sessionId, AgentSessionOps.Msg("assistant", result.Error ?? "Agent 失败", null, runId));
            // 失败原因以 user 角色系统注记进 LLM 轨（禁止伪装 assistant——模型会学样）。
            AgentSessionOps.AppendLlm(Db, sessionId, new AgentLlmMessage
            {
                Role = "user",
                Content = $"[系统] 上一轮 Agent 运行失败（{result.Error ?? "未知错误"}），未产生答复。",
                RunId = runId,
            });
            Runs.Fail(runId, result.Error ?? "agent failed");
            var failed = Runs.Get(runId);
            if (failed != null) PublishAgent(failed, "error");
        }
    }

    static string TruncAgent(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";

    /// <summary>scope=agent 事件唯一出口：screenId 走 EventHub 的 canvasId 位（SSE 序列化为 screenId），runId 走 taskId，sessionId 走 commandId。</summary>
    void PublishAgent(AgentRunSnapshot snap, string kind, string? payload = null)
    {
        Events.Publish("agent", null, snap.ScreenId, snap.RunId, commandId: snap.SessionId, agentKind: kind, payload: payload);
    }

    void PublishAgentSessionEvent(string screenId, string? sessionId)
    {
        Events.Publish("agent", null, screenId, sessionId, agentKind: "session");
    }

    static object ToAgentDto(AgentRunSnapshot snap) => new
    {
        runId = snap.RunId,
        sessionId = snap.SessionId,
        // 老契约字段名 projectId：ui-split 里承载 screenId。
        projectId = snap.ScreenId,
        canvasId = (string?)null,
        status = snap.Status,
        reply = snap.Reply,
        reasoning = snap.Reasoning,
        streamedContent = snap.StreamedContent,
        streamedReasoning = snap.StreamedReasoning,
        error = snap.Error,
        ask = snap.Ask,
        usage = snap.Usage == null ? null : new
        {
            promptTokens = snap.Usage.PromptTokens,
            completionTokens = snap.Usage.CompletionTokens,
            cachedTokens = snap.Usage.CachedTokens,
            maxContextTokens = snap.UsageContextLimit,
        },
        steps = snap.Steps.Select(s => new
        {
            index = s.Index,
            kind = s.Kind,
            tool = s.ToolName,
            toolCallId = s.ToolCallId,
            args = s.Arguments,
            result = s.Result,
            content = s.Content,
            reasoning = s.Reasoning,
            thought = s.Kind == "final" ? null : s.Content,
            usagePromptTokens = s.UsagePromptTokens,
            usageCompletionTokens = s.UsageCompletionTokens,
            usageCachedTokens = s.UsageCachedTokens,
        }).ToList(),
    };

    /// <summary>
    /// 会话 HTTP 出口视图：只给展示轨（Messages）。LlmLog 是模型回放轨（append-only），前端不用，永不出口。
    /// ui-split 不做压缩：compactionState 恒 idle、canCompact 恒 false（如实声明，不留假开关）。
    /// </summary>
    object SessionView(AgentSessionMessagesPage page)
    {
        var meta = page.Meta;
        return new
        {
            meta.SessionId,
            projectId = meta.ScreenId, // 老契约字段名 projectId：ui-split 里承载 screenId
            meta.Title,
            canvasId = (string?)null,
            meta.CreatedAt,
            meta.UpdatedAt,
            total = page.Total,
            reset = page.Reset,
            messages = page.Messages,
            compactionState = "idle",
            compactionError = (string?)null,
            canCompact = false,
            compactionUnavailableReason = "ui-split 不做历史压缩（会话短）；超上下文会明确报错并指向新建会话",
        };
    }

    static string? StrOfBody(JsonElement body, string name)
        => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}

/// <summary>LaunchAgentRun 的结果：Ok 时带 RunId；否则 Status/Error/Code 即 HTTP 应答（Code 仅 session_busy 等有语义时给）。</summary>
internal sealed record AgentRunLaunch(bool Ok, int Status, string? Error, string? Code, string? RunId)
{
    public static AgentRunLaunch Accepted(string runId) => new(true, 202, null, null, runId);
    public static AgentRunLaunch Fail(int status, string error, string? code) => new(false, status, error, code, null);
}
