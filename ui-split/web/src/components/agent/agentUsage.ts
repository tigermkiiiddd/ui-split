/**
 * Agent 对话里的 usage 文案（纯函数）。
 *
 * 抽成独立模块的原因：消息卡（AgentMessageCard）与面板底栏都要用同一套口径，
 * 而卡片必须是 memo 的——把格式化留在面板里就得给它传每次新建的闭包，memo 立刻失效。
 * 这里全是不依赖组件的纯函数，卡片可以自己算，props 只收稳定的原始值。
 */

import { fmt, msg } from "../../i18n/messages";

/** token 数格式：12345 → 12.3k。 */
export function fmtUsageTok(n: number): string {
  return n >= 10000 ? `${(n / 1000).toFixed(1)}k` : `${n}`;
}

/** 「上下文 Nk (P%)」；无 maxContext 或未上报时退化成纯 token 数。 */
export function fmtCtxCell(tok?: number | null, ctxMax?: number | null): string | null {
  if (tok == null) return null;
  const pct = ctxMax ? Math.min(999, Math.round((tok / ctxMax) * 100)) : null;
  const u = msg().editors.agent.usage;
  const tokText = fmtUsageTok(tok);
  return pct == null ? fmt(u.contextNoPct, { tok: tokText }) : fmt(u.context, { tok: tokText, pct });
}

/** 缓存命中率；prompt 未上报或为 0 不算比值。 */
export function fmtCacheCell(prompt?: number | null, cached?: number | null): string | null {
  return prompt != null && cached != null && prompt > 0 ? fmt(msg().editors.agent.usage.cache, { pct: Math.round((cached / prompt) * 100) }) : null;
}

/** 「输出 Nk」。 */
export function fmtOutCell(tok?: number | null): string | null {
  return tok == null ? null : fmt(msg().editors.agent.usage.output, { tok: fmtUsageTok(tok) });
}

/** 一轮 usage 的完整文案片段（provider 未上报的项不显示）。 */
export function usageCellsOf(
  u: { promptTokens?: number | null; completionTokens?: number | null; cachedTokens?: number | null } | null | undefined,
  ctxMax?: number | null
): string[] {
  if (u == null) return [];
  return [fmtCtxCell(u.promptTokens, ctxMax), fmtCacheCell(u.promptTokens, u.cachedTokens), fmtOutCell(u.completionTokens)].filter(
    (x): x is string => !!x
  );
}
