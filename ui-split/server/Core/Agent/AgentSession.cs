using System;
using System.Collections.Generic;
using SpritePipeline.Core.Providers;

namespace SpritePipeline.Core.Agent;

/// <summary>Agent 向用户请求的一项可点击选择。</summary>
public sealed class AgentAskOption
{
    /// <summary>按钮文字，也是用户点选后透明回传的下一条 user 消息。</summary>
    public string Label { get; set; } = "";
    /// <summary>可选的一句差异说明；不得藏入点击后才生效的额外指令。</summary>
    public string? Description { get; set; }
}

/// <summary>Agent 需要用户决定的一项高影响问题。</summary>
public sealed class AgentAskQuestion
{
    public string Question { get; set; } = "";
    public List<AgentAskOption> Options { get; set; } = new();
}

/// <summary>Agent 一次交还用户决定的一组问题；随展示消息持久化。</summary>
public sealed class AgentAskPrompt
{
    public List<AgentAskQuestion> Questions { get; set; } = new();
}

/// <summary>Agent 对话一条消息（持久化；与系统操作日志无关）。</summary>
public sealed class AgentChatMessage
{
    public string Id { get; set; } = "";
    /// <summary>user | assistant | thought | step</summary>
    public string Role { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>assistant / thought 消息的思考过程（reasoning_content）。</summary>
    public string? Thinking { get; set; }
    /// <summary>产生该消息的 agent run（user 首条消息/工具卡/终稿有；本地消息无）。</summary>
    public string? RunId { get; set; }
    /// <summary>该卡所属 ReAct 步号（thought/终稿 assistant 卡带）：前端流式卡按 runId+步号交棒。</summary>
    public int? StepIndex { get; set; }
    /// <summary>该步 LLM 调用的 token 用量（thought/终稿卡带）：前端逐卡展示上下文占 maxContext
    /// 百分比 / 缓存命中率 / 输出。provider 未上报时为 null，前端不显示对应项。</summary>
    public long? UsagePromptTokens { get; set; }
    public long? UsageCompletionTokens { get; set; }
    public long? UsageCachedTokens { get; set; }
    /// <summary>assistant 消息携带的批量追问；活动问题由前端在聊天气泡外的独立界面展示。</summary>
    public AgentAskPrompt? Ask { get; set; }
    public long CreatedAt { get; set; }
}

/// <summary>
/// 会话 LLM 消息日志条目：发给模型的 user/assistant/tool 消息保真快照（role/content/tool_calls
/// 原样，不截断、不重写）。append-only——每轮请求 = 上一轮请求前缀 + 追加尾巴。
/// 展示卡（AgentChatMessage.thought/step，截断版）与本文档分轨：眼睛看前者，模型看后者。
/// ui-split 会话短，无压力压缩：没有 marker 字段，历史超限明确报错指向开新会话（老口径）。
/// </summary>
public sealed class AgentLlmMessage
{
    /// <summary>user | assistant | tool（system 每轮确定性重建，不入日志）。</summary>
    public string Role { get; set; } = "";
    /// <summary>string，或多模态 parts 数组（回放原样）。assistant 纯 tool_calls 时可为 null。</summary>
    public object? Content { get; set; }
    /// <summary>assistant 的 reasoning_content 保真文本；中断时补齐边界后保留。</summary>
    public string? ReasoningContent { get; set; }
    /// <summary>role=tool：对应 tool_call id。</summary>
    public string? ToolCallId { get; set; }
    /// <summary>role=assistant：模型发出的工具调用（原样）。</summary>
    public List<ToolCallDto>? ToolCalls { get; set; }
    /// <summary>user 条目对应的展示消息 id（会话截断按 user 锚点成对裁两轨日志）。</summary>
    public string? DisplayId { get; set; }
    /// <summary>产生该条目的 run（排查用）。</summary>
    public string? RunId { get; set; }
    /// <summary>
    /// 压力压缩 marker 标记：非空且 0 &lt; value &lt;= 本条目下标时，回放视图遮蔽 [0..value-1] 的前缀、
    /// 以本条目摘要作为开头；原始日志 append-only 不删改。
    /// </summary>
    public int? CompactionShadowBefore { get; set; }
}

/// <summary>agent_sessions 表一行（元数据；消息与 LLM 日志各自成表）。MessageCount/LlmCount 由实现回填。</summary>
public sealed class AgentSessionRow
{
    public string SessionId { get; set; } = "";
    /// <summary>会话挂的界面 id（ui-split 身份：会话按 screenId 隔离；HTTP 契约上落在 projectId 参数位）。</summary>
    public string ScreenId { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>active | deleted（物理删除后不留行；保留位对齐表结构）。</summary>
    public string Status { get; set; } = "active";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public int MessageCount { get; set; }
    public int LlmCount { get; set; }

    /// <summary>清单视图（无消息正文）。</summary>
    public AgentSessionMeta ToMeta() => new()
    {
        SessionId = SessionId,
        ScreenId = ScreenId,
        Title = Title,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        MessageCount = MessageCount,
        LlmCount = LlmCount,
        Status = Status,
    };
}

/// <summary>会话列表项（不含消息正文）。</summary>
public sealed class AgentSessionMeta
{
    public string SessionId { get; set; } = "";
    /// <summary>会话挂的界面（ui-split 身份：会话按 screenId 隔离；老仓库此位是 projectId）。</summary>
    public string ScreenId { get; set; } = "";
    public string Title { get; set; } = "";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public int MessageCount { get; set; }
    public int LlmCount { get; set; }
    public string Status { get; set; } = "active";
}

/// <summary>展示轨读取结果（含游标增量语义）；不包含 LLM 保真轨。</summary>
public sealed class AgentSessionMessagesPage
{
    public AgentSessionMeta Meta { get; set; } = new();
    public List<AgentChatMessage> Messages { get; set; } = new();
    public int Total { get; set; }
    public bool Reset { get; set; }
}
