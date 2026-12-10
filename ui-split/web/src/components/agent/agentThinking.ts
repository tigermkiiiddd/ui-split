import type { AgentChatMessage } from "../../api";

/**
 * 思考卡（reasoning）的默认展开规则。
 *
 * 长会话里思考正文是最大的 DOM 体量（实测 1035 条会话 = 147 万字符），
 * 全部常驻会让「隐藏思考」这类全量操作卡 200ms+。
 * 规则（用户定稿）：**只有最新一条默认展开，更早的在挂载时收起**。
 *
 * 关键在"挂载时"：卡片内部用 useState 记自己的开合，已挂载的卡不因新消息到来而收起——
 * 正在看的画面不被打断（顶栏全局开关仍可一键全隐）。
 * 于是收起只发生在**重新打开会话**那一刻：老会话一进来就只剩最新一条展开。
 */
export function lastThinkingMessageId(messages: AgentChatMessage[]): string | null {
  for (let i = messages.length - 1; i >= 0; i -= 1) {
    const m = messages[i];
    if ((m.role === "assistant" || m.role === "thought") && m.thinking) return m.id;
  }
  return null;
}
