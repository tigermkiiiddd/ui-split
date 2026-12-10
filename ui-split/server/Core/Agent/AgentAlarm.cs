using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Agent;

/// <summary>闹钟登记时记下的 run 归属：唤醒时据此在同一会话起新 run（模型与原 run 一致）。</summary>
public sealed record AgentAlarmContext(
    string SessionId,
    string ProviderId,
    string ModelId,
    string? ReasoningEffort,
    string ToolName);

/// <summary>一条已结束的任务（闹钟的一个事件）。Status 为 done / failed / cancelled。</summary>
public sealed record AgentAlarmSettle(string TaskId, string Status, string? Error, AgentAlarmContext Context);

/// <summary>
/// agent 闹钟（纯内存，重启即丢）：agent 提交的异步任务结束时叫醒它——同会话起一轮新 run，
/// 让它按结果汇报或续做。没有闹钟它只能说「已提交」，永远不知道成败。
/// 时机：同会话第一条终态入队后等 coalesce 再唤醒，期间的终态合成同一次唤醒；会话有 run 在跑则顺延到该 run 结束（OnRunEnded）。
/// 起跑与落库由宿主注入的 wake 完成（返回 false = 此刻忙，稍后重试）；本类只管登记、合并与时机。
/// </summary>
public sealed class AgentAlarm
{
    readonly object _lock = new();
    readonly Dictionary<string, AgentAlarmContext> _armed = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<AgentAlarmSettle>> _pending = new(StringComparer.Ordinal);
    readonly HashSet<string> _scheduled = new(StringComparer.Ordinal);
    readonly Func<string, bool> _isRunning;
    readonly Func<string, IReadOnlyList<AgentAlarmSettle>, bool> _wake;
    readonly TimeSpan _coalesce;

    public AgentAlarm(Func<string, bool> isRunning, Func<string, IReadOnlyList<AgentAlarmSettle>, bool> wake, TimeSpan coalesce)
    {
        _isRunning = isRunning ?? throw new ArgumentNullException(nameof(isRunning));
        _wake = wake ?? throw new ArgumentNullException(nameof(wake));
        _coalesce = coalesce;
    }

    /// <summary>登记一个要盯的任务（工具结果里拿到 taskId 时调）。重复登记覆盖同一 taskId。</summary>
    public void Arm(string taskId, AgentAlarmContext ctx)
    {
        lock (_lock) _armed[taskId] = ctx;
    }

    /// <summary>任务终态入口（TaskRegistry.TaskSettled 与「登记时已经结束」两路都走这里）。未登记的任务直接忽略，只触发一次。</summary>
    public void OnTaskSettled(string taskId, string status, string? error)
    {
        lock (_lock)
        {
            if (!_armed.Remove(taskId, out var ctx)) return;
            if (!_pending.TryGetValue(ctx.SessionId, out var list))
                _pending[ctx.SessionId] = list = new List<AgentAlarmSettle>();
            list.Add(new AgentAlarmSettle(taskId, status, error, ctx));
            ScheduleLocked(ctx.SessionId);
        }
    }

    /// <summary>会话的一轮 run 结束（宿主在 run 收尾处调）：有攒着等它的终态就排一次唤醒。</summary>
    public void OnRunEnded(string sessionId)
    {
        lock (_lock)
            if (_pending.ContainsKey(sessionId)) ScheduleLocked(sessionId);
    }

    void ScheduleLocked(string sessionId)
    {
        if (!_scheduled.Add(sessionId)) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(_coalesce);
            Flush(sessionId);
        });
    }

    /// <summary>到点唤醒：会话忙则留着等 OnRunEnded；否则整批交给 wake。wake 说忙则退回并续排。</summary>
    void Flush(string sessionId)
    {
        lock (_lock) _scheduled.Remove(sessionId);
        if (_isRunning(sessionId)) return;

        List<AgentAlarmSettle>? batch = null;
        lock (_lock)
            if (!_pending.Remove(sessionId, out batch)) return;

        bool handled;
        try { handled = _wake(sessionId, batch!); }
        catch (Exception ex)
        {
            PipeLog.Error("AgentAlarm", $"闹钟唤醒异常 session={sessionId}: {ex.Message}", ex);
            handled = true; // 异常不重试（避免死循环），已落的展示卡/日志即是证据
        }
        if (handled) return;

        lock (_lock)
        {
            if (_pending.TryGetValue(sessionId, out var newer)) batch!.AddRange(newer);
            _pending[sessionId] = batch!;
            ScheduleLocked(sessionId);
        }
    }

    /// <summary>
    /// 从一次工具结果里摘出本次提交的 taskId：递归找名为 taskId 的字符串属性，ok=false 的子树跳过（失败不登记）。
    /// 工具名即调用的直接工具名（业务工具常驻，不再经 call_tool 套壳）。
    /// </summary>
    public static IReadOnlyList<(string TaskId, string Tool)> ExtractTaskIds(string? resultJson, string toolName)
    {
        var acc = new List<(string TaskId, string Tool)>();
        if (string.IsNullOrWhiteSpace(resultJson)) return acc;
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            Walk(doc.RootElement, toolName, acc);
        }
        catch (JsonException) { /* 非 JSON 结果不登记 */ }
        return acc;
    }

    static void Walk(JsonElement el, string tool, List<(string TaskId, string Tool)> acc)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray()) Walk(item, tool, acc);
            return;
        }
        if (el.ValueKind != JsonValueKind.Object) return;
        if (el.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False) return;
        if (el.TryGetProperty("taskId", out var tid) && tid.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(tid.GetString()))
            acc.Add((tid.GetString()!, tool));
        foreach (var p in el.EnumerateObject())
            if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Walk(p.Value, tool, acc);
    }

    /// <summary>一条终态的人话描述（唤醒注记与展示卡共用）。生图成功注明已落为界面新版本。</summary>
    public static string DescribeSettle(AgentAlarmSettle s)
    {
        var tool = s.Context.ToolName;
        return s.Status switch
        {
            "done" when tool == "ui_split_generate" => $"{s.TaskId}（{tool}）完成，图已落为该界面的新版本",
            "done" => $"{s.TaskId}（{tool}）完成",
            "failed" => $"{s.TaskId}（{tool}）失败：{Trunc(s.Error ?? "未知错误", 400)}",
            "cancelled" => $"{s.TaskId}（{tool}）已取消",
            _ => $"{s.TaskId}（{tool}）状态 {s.Status}",
        };
    }

    /// <summary>唤醒时送进 LLM 轨的 user 角色系统注记（不冒充用户发言）。</summary>
    public static string BuildNote(IReadOnlyList<AgentAlarmSettle> batch)
        => "[系统] 闹钟：你提交的任务已结束——" + DescribeBatch(batch) + "。按结果向用户汇报。只续做用户原话已经要求的步骤；用户没要的下一阶段（如出图后拆层）不要开始，停下来问。";

    /// <summary>一批终态的人话摘要（展示卡「⏰ 任务结束：…」与注记共用这一段）。</summary>
    public static string DescribeBatch(IReadOnlyList<AgentAlarmSettle> batch)
        => string.Join("；", batch.Select(DescribeSettle));

    static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
