import { memo, useState } from "react";
import type { AgentChatMessage } from "../../api";
import { AgentMarkdown } from "../AgentMarkdown";
import { fmtCacheCell, fmtCtxCell, fmtOutCell } from "./agentUsage";
import { useMessages } from "../../i18n/useMessages";
import { fmt, plural } from "../../i18n/format";

/**
 * 单条会话消息卡（**memo**）。
 *
 * 为什么必须拆成独立 memo 组件：会话长到上千条时，面板每次状态变化（每步落盘回源、
 * usage 更新、忙碌态翻转）都会重建整棵消息元素树并逐个比对。拆到这里之后，
 * 只有**真正变了的卡**参与重算——未变的卡 memo 直接短路，代价与历史长度解耦。
 *
 * props 全部是稳定值或稳定回调（回调用 ref 包一层，见 AgentPanel），
 * 消息对象本身在增量拼装时保持同一引用，故 memo 能真正命中。
 */
export const AgentMessageCard = memo(function AgentMessageCard({
  message: m,
  isPendingAsk,
  showThinking,
  /** 思考正文默认展开（只有最新一条为真）；**只作挂载时的初值**，之后由卡片自己管。 */
  defaultThinkingOpen,
  busy,
  ctxMax,
  onRerun,
  onReedit,
}: {
  message: AgentChatMessage;
  /** 该卡是当前待回答的 ask（只对带 ask 的卡有意义）。 */
  isPendingAsk: boolean;
  showThinking: boolean;
  defaultThinkingOpen: boolean;
  busy: boolean;
  /** 所选模型上下文上限（null=不显示百分比）。 */
  ctxMax: number | null;
  onRerun: (messageId: string, text: string) => void;
  onReedit: (messageId: string, text: string) => void;
}) {
  // 开合是卡片自己的状态、初值只在挂载时取一次：新消息到来不会把已展开的旧卡收起来，
  // 正在读的画面不被打断。收起只发生在重新打开会话（重新挂载）那一刻。
  const [thinkingOpen, setThinkingOpen] = useState(defaultThinkingOpen);
  const m0 = useMessages();
  const c = m0.editors.agent.card;
  const th = m0.editors.agent.thinking;

  // 两段式：正文气泡（旧会话的 ask 卡可能带文字）+ 占位行；问题本体在独立提问面板
  if (m.role === "assistant" && (m.ask?.questions?.length ?? 0) > 0) {
    return (
      <div>
        {m.text && (
          <div className="agent-msg bot">
            <AgentMarkdown text={m.text} />
          </div>
        )}
        <div className={`agent-ask-history ${isPendingAsk ? "pending" : "answered"}`}>
          <span aria-hidden="true">◇</span>
          {isPendingAsk ? plural(m.ask!.questions.length, c.askPending) : plural(m.ask!.questions.length, c.askDone)}
        </div>
      </div>
    );
  }

  // 压缩分割卡：后端随 marker 落轨派生；分割线以上的旧对话已被压缩成摘要
  if (m.role === "compaction") {
    return (
      <div className="agent-msg-compaction">
        <div className="agent-compaction-line">
          <span>{c.compacted}</span>
        </div>
        <div className="agent-compaction-summary">
          <AgentMarkdown text={m.text} />
        </div>
      </div>
    );
  }

  // 用户消息：气泡 + 下方外侧操作行（重跑/编辑），操作常驻可见
  if (m.role === "user") {
    return (
      <div className="agent-msg-user">
        <div className="agent-msg user">
          <AgentMarkdown text={m.text} mentions={m.mentions} />
        </div>
        <span className="agent-msg-actions">
          <button
            type="button"
            title={c.rerunTitle}
            disabled={busy}
            onClick={() => onRerun(m.id, m.text)}
          >
            ↻ {c.rerun}
          </button>
          <button
            type="button"
            title={c.editTitle}
            disabled={busy}
            onClick={() => onReedit(m.id, m.text)}
          >
            ✎ {c.edit}
          </button>
        </span>
      </div>
    );
  }

  const isModelCard = m.role === "assistant" || m.role === "thought";
  const hasUsage = m.usagePromptTokens != null || m.usageCompletionTokens != null;
  return (
    <div className={`agent-msg ${m.role === "step" ? "step" : m.role === "thought" ? "thought" : "bot"}`}>
      {isModelCard && m.thinking && showThinking && (
        thinkingOpen ? (
          <div className="agent-thinking">
            <button
              type="button"
              className="agent-thinking-label agent-thinking-label-btn"
              title={th.collapseTitle}
              onClick={() => setThinkingOpen(false)}
            >
              {th.headOpen}
            </button>
            <pre>{m.thinking}</pre>
          </div>
        ) : (
          <button
            type="button"
            className="agent-thinking-collapsed"
            title={th.expandTitle}
            onClick={() => setThinkingOpen(true)}
          >
            {fmt(th.headCollapsed, { n: m.thinking.length.toLocaleString() })}
          </button>
        )
      )}
      {isModelCard ? <AgentMarkdown text={m.text} /> : m.text}
      {/* 该步 LLM 调用用量逐卡显式展示（provider 未上报的项不显示） */}
      {isModelCard && hasUsage && (
        <div className="agent-msg-usage">
          {[fmtCtxCell(m.usagePromptTokens, ctxMax), fmtCacheCell(m.usagePromptTokens, m.usageCachedTokens), fmtOutCell(m.usageCompletionTokens)]
            .filter(Boolean)
            .join(" · ")}
        </div>
      )}
    </div>
  );
});
