using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SpritePipeline.Core.Providers;

namespace SpritePipeline.Core.Agent;

/// <summary>一次 Agent 运行的内存快照（SSE 只推 id，前端按 runId 回源）。</summary>
public sealed class AgentRunSnapshot
{
    public string RunId { get; set; } = "";
    /// <summary>run 挂的界面 id（ui-split 身份；老仓库此位是 projectId）。</summary>
    public string ScreenId { get; set; } = "";
    public string? SessionId { get; set; }
    /// <summary>running | done | failed</summary>
    public string Status { get; set; } = "running";
    public string? Reply { get; set; }
    public string? Reasoning { get; set; }
    /// <summary>流式累计 content（前端断线回源用）。</summary>
    public string? StreamedContent { get; set; }
    /// <summary>流式累计 thinking（前端断线回源用）。</summary>
    public string? StreamedReasoning { get; set; }
    public string? Error { get; set; }
    /// <summary>本轮以 ask_user 正常结束时的交互问题。</summary>
    public AgentAskPrompt? Ask { get; set; }
    /// <summary>最新一次 LLM 调用上报的 usage（完整前缀口径；provider 不给则 null）。</summary>
    public ToolChatUsage? Usage { get; set; }
    /// <summary>产生 Usage 的模型上下文上限，前端百分比按这次实测所属模型计算。</summary>
    public int? UsageContextLimit { get; set; }
    public List<ReActStep> Steps { get; set; } = new();
}

/// <summary>进程内 Agent 运行表；权威进度在此，经 SSE scope=agent 通知前端回源。</summary>
public sealed class AgentRunStore
{
    readonly ConcurrentDictionary<string, AgentRunSnapshot> _runs = new();
    readonly ConcurrentDictionary<string, StringBuilder> _streamedContent = new();
    readonly ConcurrentDictionary<string, StringBuilder> _streamedReasoning = new();

    public AgentRunSnapshot Create(string screenId, string? sessionId = null)
    {
        var id = "ar_" + Guid.NewGuid().ToString("N");
        var snap = new AgentRunSnapshot
        {
            RunId = id,
            ScreenId = screenId,
            SessionId = sessionId,
            Status = "running",
        };
        _runs[id] = snap;
        _streamedContent[id] = new StringBuilder();
        _streamedReasoning[id] = new StringBuilder();
        return snap;
    }

    public AgentRunSnapshot? Get(string runId)
        => string.IsNullOrEmpty(runId) ? null : _runs.TryGetValue(runId, out var s) ? s : null;

    /// <summary>当前仍在运行的 Agent run 数（空闲退出判据用）。</summary>
    public int RunningCount => _runs.Values.Count(s => s.Status == "running");

    /// <summary>会话级互斥检查：运行中不允许同会话再开 run / 手动压缩，避免追加日志交错。</summary>
    public bool AnyRunning(string screenId, string sessionId)
        => _runs.Values.Any(s => s.Status == "running"
            && string.Equals(s.ScreenId, screenId, StringComparison.Ordinal)
            && string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));

    /// <summary>会话维度的运行中判断（不限界面）：闹钟唤醒判忙用——会话改挂界面后 run 的 ScreenId 也跟着变，但只看会话更稳。</summary>
    public bool AnyRunningInSession(string sessionId)
        => _runs.Values.Any(s => s.Status == "running"
            && string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));

    /// <summary>run 跟着会话改挂到新界面（之后的 SSE 事件按新界面发）。</summary>
    public void MoveScreen(string runId, string screenId)
    {
        if (!_runs.TryGetValue(runId, out var s)) return;
        lock (s) s.ScreenId = screenId;
    }

    /// <summary>更新当前 run 最近一次主 LLM API 实测 usage；失败终态不清除此值。</summary>
    public bool UpdateUsage(string runId, ToolChatUsage usage, int contextLimit)
    {
        if (!_runs.TryGetValue(runId, out var s) || usage == null) return false;
        lock (s)
        {
            s.Usage = usage;
            s.UsageContextLimit = contextLimit > 0 ? contextLimit : null;
        }
        return true;
    }

    public void AppendStep(string runId, ReActStep step)
    {
        if (!_runs.TryGetValue(runId, out var s)) return;
        lock (s)
        {
            s.Steps.Add(step);
            if (!string.IsNullOrEmpty(step.Content) && step.Kind == "final")
                s.Reply = step.Content;
            if (!string.IsNullOrEmpty(step.Reasoning) && step.Kind == "final")
                s.Reasoning = step.Reasoning;
        }
    }

    public void AppendToken(string runId, AgentTokenDelta delta)
    {
        if (!_runs.TryGetValue(runId, out var s)) return;
        if (!string.IsNullOrEmpty(delta.ContentDelta))
        {
            var sb = _streamedContent.GetOrAdd(runId, _ => new StringBuilder());
            lock (s) { sb.Append(delta.ContentDelta); s.StreamedContent = sb.ToString(); }
        }
        if (!string.IsNullOrEmpty(delta.ReasoningDelta))
        {
            var sb = _streamedReasoning.GetOrAdd(runId, _ => new StringBuilder());
            lock (s) { sb.Append(delta.ReasoningDelta); s.StreamedReasoning = sb.ToString(); }
        }
    }

    public void Complete(string runId, string? reply, string? reasoning, ToolChatUsage? usage = null,
        AgentAskPrompt? ask = null)
    {
        if (!_runs.TryGetValue(runId, out var s)) return;
        lock (s)
        {
            s.Status = "done";
            s.Reply = reply ?? s.Reply;
            s.Reasoning = reasoning ?? s.Reasoning;
            if (usage != null) s.Usage = usage;
            s.Ask = ask;
        }
        _streamedContent.TryRemove(runId, out _);
        _streamedReasoning.TryRemove(runId, out _);
    }

    public void Fail(string runId, string error)
    {
        if (!_runs.TryGetValue(runId, out var s)) return;
        lock (s)
        {
            s.Status = "failed";
            s.Error = error;
        }
        _streamedContent.TryRemove(runId, out _);
        _streamedReasoning.TryRemove(runId, out _);
    }
}
