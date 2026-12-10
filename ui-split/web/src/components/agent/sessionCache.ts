import type { AgentChatMessage } from "../../api";

/**
 * Agent 会话展示轨的页面级缓存：日常更新走增量拉取（游标 = 条数 + 末条 id），
 * 全量只在首次打开会话/游标失配回落时发生——大会话整段重传既慢又挤爆浏览器。
 * 缓存与页面同生命周期（模块单例），切项目/切会话回来命中即秒开，再增量补齐。
 * 后端截断（rerun/re-edit）会改写历史，游标校验不过自动回落全量，无需主动失效。
 */
const MAX_SESSIONS = 30;
const cache = new Map<string, AgentChatMessage[]>();

export function cachedSessionMessages(sessionId: string): AgentChatMessage[] | null {
  const hit = cache.get(sessionId);
  if (!hit) return null;
  // Map 按插入序淘汰：命中即重插，保住最近使用的会话
  cache.delete(sessionId);
  cache.set(sessionId, hit);
  return hit;
}

export function storeSessionMessages(sessionId: string, messages: AgentChatMessage[]): void {
  cache.delete(sessionId);
  cache.set(sessionId, messages);
  while (cache.size > MAX_SESSIONS) {
    const oldest = cache.keys().next().value;
    if (oldest === undefined) break;
    cache.delete(oldest);
  }
}

export function evictSessionMessages(sessionId: string): void {
  cache.delete(sessionId);
}

/** 回源游标：缓存条数 + 末条消息 id（空会话 since=0 无锚点，后端直接给全量）。 */
export function sessionCursor(messages: AgentChatMessage[]): { since: number; lastId: string } {
  const last = messages.length > 0 ? messages[messages.length - 1] : null;
  return { since: messages.length, lastId: last?.id ?? "" };
}
