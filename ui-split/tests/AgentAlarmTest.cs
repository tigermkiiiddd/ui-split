using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Agent;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// agent 闹钟：登记/合并/忙时顺延（AgentAlarm 纯单元）、工具结果的 taskId 摘取、ui_split_task_status 的声明与分发，
/// 以及一条端到端唤醒（生图提交 → 任务结束 → 同会话第二轮 run，LLM 轨里是 user 角色的 [系统] 闹钟注记）。
/// </summary>
public class AgentAlarmTest
{
    static AgentAlarmContext Ctx(string session, string tool = "ui_split_generate")
        => new(session, "mock", "qwen-mock", null, tool);

    static async Task<bool> WaitUntilAsync(Func<bool> cond, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!cond() && DateTime.UtcNow < deadline) await Task.Delay(10);
        return cond();
    }

    static (AgentAlarm Alarm, ConcurrentQueue<IReadOnlyList<AgentAlarmSettle>> Wakes) NewAlarm(
        Func<string, bool>? isRunning = null, Func<string, bool>? wakeHandled = null)
    {
        var wakes = new ConcurrentQueue<IReadOnlyList<AgentAlarmSettle>>();
        var alarm = new AgentAlarm(
            isRunning ?? (_ => false),
            (sid, batch) =>
            {
                if (wakeHandled != null && !wakeHandled(sid)) return false;
                wakes.Enqueue(batch);
                return true;
            },
            TimeSpan.FromMilliseconds(120));
        return (alarm, wakes);
    }

    [Fact]
    public void BuildNote_TellsAgentToStopAtUnrequestedNextStage()
    {
        // 闹钟注记不得鼓励模型自行续做用户没要的下一阶段（如出图后自动拆层）
        var note = AgentAlarm.BuildNote(Array.Empty<AgentAlarmSettle>());
        Assert.Contains("只续做用户原话已经要求的步骤", note, StringComparison.Ordinal);
        Assert.Contains("停下来问", note, StringComparison.Ordinal);
        Assert.DoesNotContain("接着做", note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coalesces_SettlesInOneSession_IntoOneWake()
    {
        var (alarm, wakes) = NewAlarm();
        alarm.Arm("task_1", Ctx("s1"));
        alarm.Arm("task_2", Ctx("s1"));
        alarm.OnTaskSettled("task_1", "failed", "显存不足");
        alarm.OnTaskSettled("task_2", "done", null);

        Assert.True(await WaitUntilAsync(() => !wakes.IsEmpty, 3000));
        await Task.Delay(300); // 给多余的唤醒（若有）出现的时间
        Assert.Single(wakes);
        var batch = wakes.Single();
        Assert.Equal(2, batch.Count);
        Assert.Contains(batch, s => s.TaskId == "task_1" && s.Status == "failed" && s.Error == "显存不足");
        Assert.Contains(batch, s => s.TaskId == "task_2" && s.Status == "done");
    }

    [Fact]
    public async Task UnarmedSettle_IsIgnored_AndArmedSettle_FiresOnce()
    {
        var (alarm, wakes) = NewAlarm();
        alarm.OnTaskSettled("ghost", "done", null);
        alarm.Arm("task_1", Ctx("s1"));
        alarm.OnTaskSettled("task_1", "done", null);
        alarm.OnTaskSettled("task_1", "done", null); // 登记时补发与订阅撞车：只叫醒一次

        Assert.True(await WaitUntilAsync(() => !wakes.IsEmpty, 3000));
        await Task.Delay(300);
        Assert.Single(wakes);
        Assert.Single(wakes.Single());
    }

    [Fact]
    public async Task Defers_WhileSessionRuns_AndWakesWhenRunEnds()
    {
        var running = true;
        var (alarm, wakes) = NewAlarm(isRunning: _ => running);
        alarm.Arm("task_1", Ctx("s1"));
        alarm.OnTaskSettled("task_1", "done", null);

        await Task.Delay(400);
        Assert.Empty(wakes); // 会话还在跑：不叫醒

        running = false;
        alarm.OnRunEnded("s1");
        Assert.True(await WaitUntilAsync(() => !wakes.IsEmpty, 3000));
        Assert.Single(wakes);
    }

    [Fact]
    public async Task WakeSaysBusy_BatchIsKeptAndRetried()
    {
        var busyOnce = true;
        var (alarm, wakes) = NewAlarm(wakeHandled: _ =>
        {
            if (!busyOnce) return true;
            busyOnce = false;
            return false;
        });
        alarm.Arm("task_1", Ctx("s1"));
        alarm.OnTaskSettled("task_1", "done", null);

        Assert.True(await WaitUntilAsync(() => !wakes.IsEmpty, 3000));
        Assert.Single(wakes);
        Assert.Equal("task_1", wakes.Single().Single().TaskId);
    }

    [Fact]
    public void ExtractTaskIds_TakesDirectSubmitTaskId_AndSkipsFailures()
    {
        // 直接工具结果：工具名即调用名，taskId 被摘取
        var one = AgentAlarm.ExtractTaskIds("{\"ok\":true,\"taskId\":\"task_1\"}", "ui_split_generate");
        Assert.Equal(new[] { ("task_1", "ui_split_generate") }, one.ToArray());

        // 失败的结果不登记
        var failed = AgentAlarm.ExtractTaskIds("{\"ok\":false,\"error\":\"x\",\"taskId\":\"task_2\"}", "ui_split_generate");
        Assert.Empty(failed);

        // 非 JSON 结果不登记、不抛异常
        Assert.Empty(AgentAlarm.ExtractTaskIds("not json", "ui_split_generate"));
    }

    [Fact]
    public void TaskStatusTool_IsDeclared_InPrompt_AndDispatchedWithGuard()
    {
        Assert.Contains("ui_split_task_status", AgentToolSchema.ToolNames);
        Assert.NotNull(AgentToolSchema.GetFunction("ui_split_task_status"));
        Assert.Contains("ui_split_task_status", AgentSystemPrompt.Compose(null));
    }

    [Fact]
    public async Task TaskStatusTool_Dispatches_AndReportsUnknownTask()
    {
        var tools = new AgentTools();
        var unwired = await tools.ExecuteAsync("ui_split_task_status", "{\"taskId\":\"task_9\"}");
        Assert.DoesNotContain("未知工具", unwired);
        Assert.Contains("未装配", unwired);

        // 宿主查不到（或不属于本租户）返回 null：精确报错并点名 taskId
        tools.GetTaskStatus = _ => null;
        var missing = await tools.ExecuteAsync("ui_split_task_status", "{\"taskId\":\"task_9\"}");
        Assert.Contains("任务不存在：task_9", missing);

        tools.GetTaskStatus = id => new { taskId = id, status = "failed", error = "boom" };
        var found = await tools.ExecuteAsync("ui_split_task_status", "{\"taskId\":\"task_9\"}");
        Assert.Contains("\"status\":\"failed\"", found);
    }
}

/// <summary>端到端唤醒：走 AgentRunTest 的装配（脚本化文本模型 + mock 生图），需串行（进程级注入点）。</summary>
[Collection("ui-split-agent-serial")]
public class AgentAlarmE2eTest
{
    static async Task<bool> WaitUntilAsync(Func<bool> cond, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!cond() && DateTime.UtcNow < deadline) await Task.Delay(50);
        return cond();
    }

    /// <summary>第 1 次请求发 tool_call（序列里的每一条），之后一律给终稿；脚本化模型，不出网。</summary>
    sealed class AlarmScriptHandler : HttpMessageHandler
    {
        readonly (string Name, object Args)[] _calls;
        int _n;
        public AlarmScriptHandler(params (string Name, object Args)[] calls) => _calls = calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var i = Interlocked.Increment(ref _n) - 1;
            object payload = i < _calls.Length
                ? new
                {
                    choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id = $"call_{i}", type = "function",
                        function = new { name = _calls[i].Name, arguments = JsonSerializer.Serialize(_calls[i].Args) } } } },
                        finish_reason = "tool_calls" } },
                }
                : new { choices = new[] { new { delta = new { content = "已提交，等结果。" }, finish_reason = "stop" } } };
            var sse = "data: " + JsonSerializer.Serialize(payload) + "\n\ndata: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
        }
    }

    [Fact]
    public async Task TaskSettle_WakesSameSession_WithSystemNoteInLlmLog()
    {
        var dir = AgentRunTest.TempDir();
        try
        {
            var (app, screenId) = AgentRunTest.BuildApp(dir);
            // 生图只读画布上的版面：先经 ui_split_layout 把框写上，再让脚本直接调 ui_split_generate（常驻工具）。
            var layout = new SpritePipeline.Core.Agent.AgentTools(uiSplit: UiSplitRuntime.Service(app)) { ScreenId = screenId };
            Assert.Contains("\"ok\":true", await layout.ExecuteAsync("ui_split_layout",
                """{"layout":{"width":64,"height":32,"summary":{"caption":"按钮界面"},"items":[{"label":"object","caption":"开始按钮","rect":{"x":0,"y":0,"w":32,"h":16}}]}}"""));
            StudioApp.ChatHandlerOverrideForTests = _ => new AlarmScriptHandler(
                ("ui_split_generate", new { }));

            var acc = AgentRunTest.JsonOf(await AgentRunTest.Send(app.Router, "POST", $"/api/agent/run?projectId={screenId}",
                JsonSerializer.Serialize(new { message = "出一个开始按钮" })));
            var runId = acc.GetProperty("runId").GetString()!;
            var sessionId = acc.GetProperty("sessionId").GetString()!;

            // 第一轮结束后，闹钟唤醒第二轮；等它的注记落进 LLM 轨
            var landed = await WaitUntilAsync(() =>
                app.Db.ListAgentLlm(sessionId)
                    .Any(m => m.Role == "user" && (m.Content?.ToString() ?? "").StartsWith("[系统] 闹钟", StringComparison.Ordinal)), 30000);
            Assert.True(landed, "闹钟唤醒的 [系统] 注记未出现在 LLM 轨");
            Assert.Equal("done", app.Runs.Get(runId)?.Status);

            var llm = app.Db.ListAgentLlm(sessionId);
            var note = llm.Single(m => m.Role == "user" && (m.Content?.ToString() ?? "").StartsWith("[系统] 闹钟", StringComparison.Ordinal));
            Assert.Contains("ui_split_generate", note.Content?.ToString());

            // 展示轨：只有一张「⏰」步骤卡，不冒充用户气泡
            var msgs = app.Db.ListAgentMessages(sessionId, null, null).Messages;
            Assert.Contains(msgs, m => m.Role == "step" && (m.Text ?? "").StartsWith("⏰ 任务结束", StringComparison.Ordinal));
            Assert.DoesNotContain(msgs, m => m.Role == "user" && (m.Text ?? "").Contains("闹钟", StringComparison.Ordinal));
        }
        finally
        {
            StudioApp.ChatHandlerOverrideForTests = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* 临时目录删除失败不碍事 */ }
        }
    }
}
