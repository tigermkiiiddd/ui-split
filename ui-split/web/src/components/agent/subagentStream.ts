import { useCallback, useSyncExternalStore } from "react";
import type { SubagentGroup } from "./subagentProgress";

/**
 * 子代理 token 流的唯一前端瞬态仓（纯展示，不落库）。
 *
 * 与主会话流式同一纪律：token 增量高频，只喂子代理记录的流式卡；
 * 落盘条目按 (agentId, 段落, 步) 接替——存在更靠后的落盘条目时，该步的流式内容即作废。
 * 每个 (agentId, segment) 只保留**当前未落盘的一步**：新的步开流时上一段未落盘的流式内容
 * （工具调用轮的说明文字）由后端 narration 事件落盘接替，这里直接换槽。
 */

export interface SubagentStreamState {
  /** `${agentId}#${segment}` → 当前正在流的步。 */
  steps: Record<string, { step: number; text: string; thinking: string; notice?: string }>;
}

interface PendingDelta {
  text: string;
  thinking: string;
  notice?: string;
}

// 快照不可变：每次变更整体换引用。useSyncExternalStore 按引用比较快照，
// 就地改 steps 而快照对象不换 = 订阅者被通知了也不重渲染（流式卡冻住，只在落盘回源时跳一下）。
let state: SubagentStreamState = { steps: {} };
const listeners = new Set<() => void>();
const pending = new Map<string, { step: number; delta: PendingDelta }>();
let flushTimer: number | null = null;
const FLUSH_INTERVAL_MS = 100;

function notify(): void {
  listeners.forEach((l) => l());
}

function flush(): void {
  flushTimer = null;
  if (pending.size === 0) return;
  const batch = [...pending.entries()];
  pending.clear();
  const steps = { ...state.steps };
  for (const [key, p] of batch) {
    const prior = steps[key];
    // 同一 (专家,段落) 内步号前进 = 上一轮的流式内容已被落盘条目接替，槽位重置
    const same = prior && prior.step === p.step;
    steps[key] = {
      step: p.step,
      text: (same ? prior!.text : "") + p.delta.text,
      thinking: (same ? prior!.thinking : "") + p.delta.thinking,
      notice: p.delta.notice ?? (same ? prior!.notice : undefined),
    };
  }
  state = { steps };
  notify();
}

function schedule(): void {
  if (flushTimer != null) return;
  flushTimer = globalThis.setTimeout(flush, FLUSH_INTERVAL_MS) as unknown as number;
}

/** 消费一条 SSE subagent-token 事件（payload 为 JSON 字符串）。 */
export function applySubagentToken(payload?: string | null): void {
  let delta: {
    agentId?: string;
    segment?: number;
    step?: number;
    contentDelta?: string;
    reasoningDelta?: string;
    resetStream?: boolean;
    notice?: string;
  } = {};
  try {
    delta = JSON.parse(payload || "{}") as typeof delta;
  } catch {
    return; // 非 JSON 由上游丢弃
  }
  if (!delta.agentId) return;
  const segment = typeof delta.segment === "number" && delta.segment > 0 ? delta.segment : 1;
  const step = typeof delta.step === "number" ? delta.step : 0;
  const key = `${delta.agentId}#${segment}`;
  if (delta.resetStream) {
    pending.delete(key);
    if (state.steps[key]) {
      state = { steps: { ...state.steps, [key]: { step, text: "", thinking: "", notice: delta.notice } } };
      notify();
    }
  }
  const slot = pending.get(key);
  const base = slot && slot.step === step ? slot.delta : { text: "", thinking: "" };
  pending.set(key, {
    step,
    delta: {
      text: base.text + (delta.contentDelta ?? ""),
      thinking: base.thinking + (delta.reasoningDelta ?? ""),
      notice: delta.notice ?? base.notice,
    },
  });
  schedule();
}

/** 段落结束/取消：丢弃该段的流式槽（落盘条目才是权威）。 */
export function clearSubagentStream(agentId: string, segment?: number): void {
  const next = { ...state.steps };
  let changed = false;
  for (const key of Object.keys(state.steps)) {
    if (!key.startsWith(`${agentId}#`)) continue;
    if (segment != null && key !== `${agentId}#${segment}`) continue;
    pending.delete(key);
    delete next[key];
    changed = true;
  }
  if (!changed) return;
  state = { steps: next };
  notify();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

function getSnapshot(): SubagentStreamState {
  return state;
}

/** 子代理记录视图订阅当前流式槽（每批 token 只唤醒这个窄组件）。 */
export function useSubagentStream() {
  return useSyncExternalStore(
    useCallback((listener: () => void) => subscribe(listener), []),
    getSnapshot,
    getSnapshot
  );
}

/** 取某 (专家,段落) 当前未落盘的流式内容（无则 null）。 */
export function subagentStreamOf(
  stream: SubagentStreamState,
  agentId: string,
  segment: number
): { step: number; text: string; thinking: string; notice?: string } | null {
  return stream.steps[`${agentId}#${segment}`] ?? null;
}

/**
 * 专家记录段尾该不该挂流式卡：只看落盘记录派生——最新段仍在进行、且该步还没有落盘条目接替。
 * 不依赖「本页面发起过这轮 run」的瞬态：页面中途刷新/重开后，token 一到流式卡照样接上。
 */
export function subagentLiveTail(
  stream: SubagentStreamState,
  group: SubagentGroup
): { step: number; text: string; thinking: string; notice?: string } | null {
  const last = group.segments[group.segments.length - 1];
  if (!last || last.status !== "running") return null;
  const slot = subagentStreamOf(stream, group.agentId, last.segment);
  if (!slot || (!slot.text && !slot.thinking)) return null;
  // 该步（或更靠后的步）已有落盘条目 = 流式内容作废，落盘卡才是权威
  if (last.items.some((item) => item.step != null && item.step >= slot.step)) return null;
  return slot;
}

/** 当前快照（非 React 消费者 / 测试用）。 */
export function subagentStreamSnapshot(): SubagentStreamState {
  return state;
}
