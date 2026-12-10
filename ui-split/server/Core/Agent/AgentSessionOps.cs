using System;
using System.Collections.Generic;
using System.Linq;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Store;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// Agent 会话读写辅助（落盘经 IStudioStore）。会话含两轨日志：
/// Messages=展示卡（给眼睛看，可截断），LlmLog=LLM 消息保真日志（给模型看，append-only，
/// 跨轮重写=丢工具结果正文 + KV 前缀缓存失效）。截断（rerun/edit）以 user 消息为锚点成对裁两轨。
/// ui-split 压力压缩走 append-only marker 遮蔽（CompactionShadowBefore），回放视图 = marker + 未遮蔽后段 + 装载期修复。
/// </summary>
public static class AgentSessionOps
{
    public static AgentSessionRow Create(string screenId, string? title = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new AgentSessionRow
        {
            SessionId = "as_" + Guid.NewGuid().ToString("N"),
            ScreenId = screenId,
            Title = string.IsNullOrWhiteSpace(title) ? "新对话" : title!.Trim(),
            Status = "active",
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    public static AgentChatMessage Msg(string role, string text, string? thinking = null, string? runId = null, int? stepIndex = null)
        => new()
        {
            Id = "am_" + Guid.NewGuid().ToString("N"),
            Role = role,
            Text = text ?? "",
            Thinking = thinking,
            RunId = runId,
            StepIndex = stepIndex,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };

    public static void Append(IStudioStore store, string sessionId, AgentChatMessage message)
        => store.AppendAgentMessage(sessionId, message);

    /// <summary>追加一条 LLM 消息日志（append-only，不改既有条目）。压缩 marker 同步在展示轨插压缩分割卡。</summary>
    public static void AppendLlm(IStudioStore store, string sessionId, AgentLlmMessage entry)
    {
        store.AppendAgentLlm(sessionId, entry);
        if (entry.CompactionShadowBefore is int shadow && shadow > 0)
            store.AppendAgentMessage(sessionId, Msg("compaction", ContentText(entry.Content) ?? "", runId: entry.RunId));
    }

    /// <summary>LLM 轨是否已有本轮 user 的孪生条目（SkipAppend 重发的前提校验）。
    /// 进程中断可能只落展示轨没落 LLM 轨（run 起步即死，如后端重启杀 in-flight run）；
    /// 缺孪生时调用方必须补种，否则模型对着空种子/断头历史裸答。
    /// 判定：LlmLog 有 user 条目且 Content 文本含本轮消息原文，或 DisplayId 对位到同文展示卡。</summary>
    public static bool HasUserTwin(IReadOnlyList<AgentLlmMessage> llmLog, IReadOnlyList<AgentChatMessage> messages, string message)
    {
        var t = (message ?? "").Trim();
        if (t.Length == 0) return false;
        foreach (var m in llmLog)
        {
            if (m.Role != "user") continue;
            if (ContentText(m.Content) is { } c && c.Contains(t, StringComparison.Ordinal)) return true;
            if (!string.IsNullOrEmpty(m.DisplayId)
                && messages.Any(x => x.Id == m.DisplayId && (x.Text ?? "").Trim() == t))
                return true;
        }
        return false;
    }

    /// <summary>看图附图落轨后的占位文本（用户决定 2026-11-29：agent 看过的图不进持久化日志，需要时重新调用看图工具）。</summary>
    public const string ImageOmittedText = "[图片已省略：看图工具当时返回的图。需要再看就重新调用该工具。]";

    /// <summary>
    /// 落轨前剥离看图附图：content 里的 image_url 部件换成 <see cref="ImageOmittedText"/>，其余部件原样保留
    /// （紧邻的文字说明里带工具名）。无图片部件时原样返回同一引用。当轮请求用的是内存中的原始 parts，不经此处。
    /// 唯一调用点：StudioDb.AppendAgentLlm（正常运行 / 会话导入 / 恢复提交都走它）。
    /// </summary>
    public static AgentLlmMessage StripImagesForLog(AgentLlmMessage entry)
    {
        if (entry.Content is null or string) return entry;
        var el = System.Text.Json.JsonSerializer.SerializeToElement(entry.Content);
        if (el.ValueKind != System.Text.Json.JsonValueKind.Array || !el.EnumerateArray().Any(IsImagePart)) return entry;
        var parts = new List<object>();
        foreach (var p in el.EnumerateArray())
            parts.Add(IsImagePart(p) ? new Dictionary<string, object> { ["type"] = "text", ["text"] = ImageOmittedText } : p);
        return new AgentLlmMessage
        {
            Role = entry.Role,
            Content = parts,
            ReasoningContent = entry.ReasoningContent,
            ToolCallId = entry.ToolCallId,
            ToolCalls = entry.ToolCalls,
            DisplayId = entry.DisplayId,
            RunId = entry.RunId,
            CompactionShadowBefore = entry.CompactionShadowBefore,
        };
    }

    static bool IsImagePart(System.Text.Json.JsonElement p)
        => p.ValueKind == System.Text.Json.JsonValueKind.Object
           && p.TryGetProperty("type", out var t)
           && t.ValueKind == System.Text.Json.JsonValueKind.String
           && t.GetString() == "image_url";

    /// <summary>LlmLog Content 取文本（SQLite JSON 往返后是 JsonElement；多模态 parts 返回 null）。</summary>
    static string? ContentText(object? content)
        => content is string s ? s
            : content is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.String ? je.GetString()
            : null;

    /// <summary>
    /// 从会话 LlmLog 装载本轮请求的种子消息（保真回放）。中断修复对齐 deepseek-harness 范式：
    /// assistant 的 tool_calls 若未配齐全部 tool 结果（进程中断导致），**缺的 call 合成
    /// TOOL_NOT_STARTED 错误结果补齐**（保留已完成的工作记录），不是整段丢弃——
    /// 这是恢复合法消息序列，不是改写历史。悬空 tool 结果（前文 assistant 不存在）无法补齐，仍丢弃。
    /// </summary>
    public static List<AgentLlmMessage> SeedFromSession(IReadOnlyList<AgentLlmMessage> log) => SeedWithSources(log).Seed;

    /// <summary>装载种子 + 每条在 LlmLog 里的绝对下标（-1=合成条目）。</summary>
    public static (List<AgentLlmMessage> Seed, List<int> SourceIndexes) SeedWithSources(IReadOnlyList<AgentLlmMessage> log)
    {
        // 压力压缩遮蔽：最后一个合法 marker（0 < shadow <= marker 下标）生效；
        // 回放视图 = marker 摘要条目 + 未被遮蔽的后段，原始日志 append-only 不动。
        var markerIdx = -1;
        var shadow = 0;
        for (var k = 0; k < log.Count; k++)
        {
            if (log[k].CompactionShadowBefore is int b && b > 0 && b <= k)
            {
                markerIdx = k;
                shadow = b;
            }
        }
        var view = new List<AgentLlmMessage>(log.Count);
        var viewSrc = new List<int>(log.Count);
        if (markerIdx >= 0)
        {
            view.Add(log[markerIdx]);
            viewSrc.Add(markerIdx);
            for (var k = shadow; k < log.Count; k++)
            {
                if (k == markerIdx) continue;
                view.Add(log[k]);
                viewSrc.Add(k);
            }
        }
        else
        {
            for (var k = 0; k < log.Count; k++)
            {
                view.Add(log[k]);
                viewSrc.Add(k);
            }
        }

        var seed = new List<AgentLlmMessage>(view.Count);
        var src = new List<int>(view.Count);
        var i = 0;
        while (i < view.Count)
        {
            var e = view[i];
            if (e.Role == "user")
            {
                seed.Add(e);
                src.Add(viewSrc[i]);
                i++;
                continue;
            }
            if (e.Role == "assistant")
            {
                if (e.ToolCalls is { Count: > 0 })
                {
                    // 历史遗留的无名 call（上游流缺 function.name 落成的 Name=""）：模型与工具表都无法解析，
                    // 原样回放会被严格上游整请求拒收（tool_calls.function.name is required）。
                    // 装载级修复：无名 call 连同其 tool 结果从回放视图成对剔除，原始日志 append-only 不动。
                    var named = e.ToolCalls.Where(tc => !string.IsNullOrEmpty(tc.Name)).ToList();
                    var dropIds = e.ToolCalls
                        .Where(tc => string.IsNullOrEmpty(tc.Name))
                        .Select(tc => tc.Id ?? "")
                        .Where(id => id.Length > 0)
                        .ToHashSet();
                    var entry = e;
                    if (dropIds.Count > 0)
                    {
                        PipeLog.Warn("Agent", $"回放修复：剔除 {dropIds.Count} 个无名工具调用（历史遗留，原始日志不动）");
                        if (named.Count == 0)
                        {
                            // 整条只剩无名 call：有正文就退化为纯文本 assistant，彻底没内容则连结果一起不回放
                            var hasContent = ContentText(e.Content) is { } t && t.Trim().Length > 0 || e.Content is not (null or string);
                            if (!hasContent && string.IsNullOrEmpty(e.ReasoningContent))
                            {
                                var j0 = i + 1;
                                while (j0 < view.Count && view[j0].Role == "tool") j0++;
                                i = j0;
                                continue;
                            }
                            entry = new AgentLlmMessage
                            {
                                Role = e.Role,
                                Content = ContentText(e.Content) is { } txt && txt.Trim().Length > 0 ? e.Content : "",
                                ReasoningContent = e.ReasoningContent,
                                ToolCallId = e.ToolCallId,
                                ToolCalls = null,
                                DisplayId = e.DisplayId,
                                RunId = e.RunId,
                            };
                        }
                        else if (named.Count != e.ToolCalls.Count)
                        {
                            entry = new AgentLlmMessage
                            {
                                Role = e.Role,
                                Content = e.Content,
                                ReasoningContent = e.ReasoningContent,
                                ToolCallId = e.ToolCallId,
                                ToolCalls = named,
                                DisplayId = e.DisplayId,
                                RunId = e.RunId,
                            };
                        }
                    }
                    var j = i + 1;
                    var got = new HashSet<string>();
                    while (j < view.Count && view[j].Role == "tool")
                    {
                        got.Add(view[j].ToolCallId ?? "");
                        j++;
                    }
                    seed.Add(entry);
                    src.Add(viewSrc[i]);
                    for (var k = i + 1; k < j; k++)
                    {
                        if (dropIds.Contains(view[k].ToolCallId ?? "")) continue; // 无名 call 的结果成对剔除
                        seed.Add(view[k]);
                        src.Add(viewSrc[k]);
                    }
                    // 缺结果的 call 合成"未执行"错误结果补齐（中断修复，保住 assistant 与已完成工具的上下文）
                    foreach (var tc in entry.ToolCalls ?? named)
                    {
                        if (got.Contains(tc.Id)) continue;
                        seed.Add(new AgentLlmMessage
                        {
                            Role = "tool",
                            ToolCallId = tc.Id,
                            Content = "{\"ok\":false,\"error\":\"工具调用未返回结果（进程中断）\",\"code\":\"TOOL_NOT_STARTED\"}",
                        });
                        src.Add(-1);
                    }
                    i = j;
                    continue;
                }
                seed.Add(e);
                src.Add(viewSrc[i]);
                i++;
                continue;
            }
            if (e.Role == "tool") break; // 悬空 tool 结果（前文 assistant 已被裁）：无法补齐，丢弃尾部
            break;
        }
        return (seed, src);
    }

    /// <summary>保留 messageId 及之前的消息，删除其后的所有消息（含 LlmLog 成对裁剪）。messageId 不存在时报错。</summary>
    public static void TruncateAfter(IStudioStore store, string sessionId, string messageId)
        => Truncate(store, sessionId, messageId, keepAnchor: true);

    /// <summary>删除 messageId 及之后的所有消息（含 LlmLog 成对裁剪）。messageId 不存在时报错。</summary>
    public static void TruncateFrom(IStudioStore store, string sessionId, string messageId)
        => Truncate(store, sessionId, messageId, keepAnchor: false);

    static void Truncate(IStudioStore store, string sessionId, string messageId, bool keepAnchor)
    {
        var session = Require(store, sessionId);
        var page = store.ListAgentMessages(sessionId, null, null);
        var messages = page.Messages;
        var idx = messages.FindIndex(m => m.Id == messageId);
        if (idx < 0) throw new InvalidOperationException("message not found: " + messageId);

        // 先算 LlmLog 裁剪边界（锚点此刻还在 Messages 里，位置对位才有效），再动展示轨
        var llmLog = store.ListAgentLlm(sessionId);
        var cut = LlmCutIndex(messages, llmLog, messageId, keepAnchor);

        var removeAt = keepAnchor ? idx + 1 : idx;
        var keepMessages = Math.Clamp(removeAt, 0, messages.Count);
        var keepLlm = cut + 1;
        store.TruncateAgentSession(sessionId, keepMessages, Math.Clamp(keepLlm, 0, llmLog.Count));
        Touch(store, sessionId);
    }

    /// <summary>
    /// 计算截断后 LlmLog 的保留边界（返回应保留的最后一条下标；-1=全清）。
    /// 锚点=user 展示消息：其 LlmLog 孪生条目（DisplayId 对位）及其后同 run 流量成段保留/丢弃。
    /// 锚点无孪生（旧会话消息）：退到最近一条有孪生的更早 user 消息，保留其整个 run。
    /// </summary>
    static int LlmCutIndex(List<AgentChatMessage> messages, List<AgentLlmMessage> llmLog, string anchorMessageId, bool keepAnchor)
    {
        var anchorIdx = llmLog.FindIndex(m => m.DisplayId == anchorMessageId);
        if (anchorIdx >= 0) return keepAnchor ? anchorIdx : anchorIdx - 1;

        var anchorPos = messages.FindIndex(m => m.Id == anchorMessageId);
        if (anchorPos < 0) return llmLog.Count - 1;
        var cut = -1;
        for (var p = anchorPos; p >= 0; p--)
        {
            var mid = messages[p].Id;
            var j = llmLog.FindIndex(m => m.DisplayId == mid && m.Role == "user");
            if (j >= 0) { cut = j; break; }
        }
        if (cut < 0) return -1;
        // 保留该 user 条目所在 run 的后续流量，直到出现「属于锚点之后 run」的下一条 user 条目
        for (var k = cut + 1; k < llmLog.Count; k++)
        {
            var d = llmLog[k].DisplayId;
            if (d == null) continue;
            var pos = messages.FindIndex(m => m.Id == d);
            if (pos > anchorPos) return k - 1;
        }
        return llmLog.Count - 1;
    }

    static void Touch(IStudioStore store, string sessionId)
        => store.TouchAgentSession(sessionId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    static AgentSessionRow Require(IStudioStore store, string sessionId)
        => store.GetAgentSessionRow(sessionId)
           ?? throw new InvalidOperationException("session not found: " + sessionId);
}
