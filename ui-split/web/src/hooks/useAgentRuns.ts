import { useCallback, useSyncExternalStore } from "react";

export interface AgentRunState {
  runId: string | null;
  streamSteps: Record<number, { text: string; thinking: string; notice?: string }>;
}

interface PendingStep {
  text: string;
  thinking: string;
  notice?: string;
}

interface PendingSession {
  runId: string | null;
  steps: Record<number, PendingStep>;
}

const FLUSH_INTERVAL_MS = 100;

/**
 * Agent run 的唯一前端瞬态仓。
 * 每个会话有自己的订阅者；token flush 只通知对应 sessionId，运行中的会话清单
 * 另有一个只在 start/end 变化的订阅。后台会话的 token 不会唤醒当前 transcript。
 */
const states = new Map<string, AgentRunState>();
const sessionListeners = new Map<string, Set<() => void>>();
const runningListeners = new Set<() => void>();
let runningSnapshot: readonly string[] = [];
const pending = new Map<string, PendingSession>();
let flushTimer: number | null = null;
const stopped = new Set<string>();

function notifySession(sessionId: string): void {
  sessionListeners.get(sessionId)?.forEach((listener) => listener());
}

function notifyRunning(): void {
  runningListeners.forEach((listener) => listener());
}

function setState(sessionId: string, state: AgentRunState | null): void {
  const wasRunning = states.has(sessionId);
  if (state) states.set(sessionId, state);
  else states.delete(sessionId);
  const isRunning = states.has(sessionId);
  notifySession(sessionId);
  if (wasRunning !== isRunning) {
    runningSnapshot = [...states.keys()];
    notifyRunning();
  }
}

function dropPending(sessionId: string): void {
  pending.delete(sessionId);
}

function flushTokenDeltas(): void {
  flushTimer = null;
  if (pending.size === 0) return;
  const batch = [...pending.entries()];
  pending.clear();
  for (const [sessionId, p] of batch) {
    if (stopped.has(sessionId)) continue;
    const current = states.get(sessionId);
    const base = current?.streamSteps ?? {};
    const merged: Record<number, { text: string; thinking: string; notice?: string }> = {};
    for (const [key, delta] of Object.entries(p.steps)) {
      const step = Number(key);
      const prior = base[step] ?? { text: "", thinking: "" };
      merged[step] = {
        text: prior.text + delta.text,
        thinking: prior.thinking + delta.thinking,
        notice: delta.notice ?? prior.notice,
      };
    }
    setState(sessionId, {
      runId: current?.runId ?? p.runId,
      streamSteps: { ...base, ...merged },
    });
  }
}

function scheduleFlush(): void {
  if (flushTimer != null) return;
  flushTimer = globalThis.setTimeout(flushTokenDeltas, FLUSH_INTERVAL_MS) as unknown as number;
}

function beginRun(sessionId: string, runId: string | null = null): void {
  stopped.delete(sessionId);
  dropPending(sessionId);
  setState(sessionId, { runId, streamSteps: {} });
}

function attachRunId(sessionId: string, runId: string): void {
  const current = states.get(sessionId);
  if (!current || current.runId === runId) return;
  setState(sessionId, { ...current, runId });
}

function applyTokenDelta(sessionId: string, runId: string | null, payload?: string | null): void {
  if (stopped.has(sessionId)) return;
  let delta: {
    step?: number;
    contentDelta?: string;
    reasoningDelta?: string;
    resetStream?: boolean;
    notice?: string;
  } = {};
  try {
    delta = JSON.parse(payload || "{}") as typeof delta;
  } catch {
    // 非 JSON token 由上游丢弃，不能破坏当前 run。
  }
  const current = states.get(sessionId);
  if (current?.runId && runId && current.runId !== runId) return;
  const step = typeof delta.step === "number" ? delta.step : 0;
  if (delta.resetStream) {
    dropPending(sessionId);
    if (current && step in current.streamSteps) {
      setState(sessionId, {
        ...current,
        streamSteps: { ...current.streamSteps, [step]: { text: "", thinking: "", notice: delta.notice } },
      });
    }
  }
  const slot = pending.get(sessionId) ?? { runId, steps: {} };
  slot.runId ??= runId;
  const stepDelta = (slot.steps[step] ??= { text: "", thinking: "" });
  stepDelta.text += delta.contentDelta ?? "";
  stepDelta.thinking += delta.reasoningDelta ?? "";
  if (delta.notice != null) stepDelta.notice = delta.notice;
  pending.set(sessionId, slot);
  scheduleFlush();
}

function endRun(sessionId: string): void {
  dropPending(sessionId);
  setState(sessionId, null);
}

function stopRun(sessionId: string): void {
  stopped.add(sessionId);
  dropPending(sessionId);
  setState(sessionId, null);
}

function subscribeSession(sessionId: string, listener: () => void): () => void {
  let listeners = sessionListeners.get(sessionId);
  if (!listeners) sessionListeners.set(sessionId, (listeners = new Set()));
  listeners.add(listener);
  return () => {
    listeners!.delete(listener);
    if (listeners!.size === 0) sessionListeners.delete(sessionId);
  };
}

function getRun(sessionId: string): AgentRunState | null {
  return states.get(sessionId) ?? null;
}

function findSessionByRunId(runId: string | null | undefined): string | null {
  if (!runId) return null;
  for (const [sessionId, state] of states) {
    if (state.runId === runId) return sessionId;
  }
  return null;
}

/** 事件兜底只需读当前快照，不建立 React 订阅。 */
function listRuns(): ReadonlyArray<readonly [string, AgentRunState]> {
  return [...states.entries()];
}

/** 仅供流式消息卡订阅；每批 token 只允许唤醒这个窄组件。 */
export function useAgentRunState(sessionId: string | null) {
  const key = sessionId ?? "";
  const subscribeRun = useCallback((listener: () => void) => (key ? subscribeSession(key, listener) : () => {}), [key]);
  const getRunSnapshot = useCallback(() => (key ? getRun(key) : null), [key]);
  return useSyncExternalStore(subscribeRun, getRunSnapshot, getRunSnapshot);
}

/**
 * 面板控制面只订阅运行生命周期。runningSessionIds 仅在开始/结束时变化，
 * 当前会话吐 token 时不会唤醒输入框、历史消息和会话菜单。
 */
export function useAgentRunRegistry() {
  const subscribeRunning = useCallback((listener: () => void) => {
    runningListeners.add(listener);
    return () => runningListeners.delete(listener);
  }, []);
  const getRunningSnapshot = useCallback(() => runningSnapshot, []);
  const runningSessionIds = useSyncExternalStore(subscribeRunning, getRunningSnapshot, getRunningSnapshot);
  return {
    runningSessionIds,
    beginRun,
    attachRunId,
    applyTokenDelta,
    stopRun,
    endRun,
    getRun,
    listRuns,
    findSessionByRunId,
  };
}
